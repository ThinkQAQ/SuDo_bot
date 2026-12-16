using Microsoft.Extensions.Options;
using SuDoBot.Web.Configuration;
using SuDoBot.Web.Models;

namespace SuDoBot.Web.Services;

public sealed class PortalStateStore
{
    private static readonly TimeSpan TaipeiOffset = TimeSpan.FromHours(8);

    private readonly SemaphoreSlim _mutex = new(1, 1);
    private readonly IWelcomePersistenceBackend _backend;
    private readonly PortalRuntimeOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<PortalStateStore> _logger;

    public PortalStateStore(
        IWelcomePersistenceBackend backend,
        IOptions<PortalRuntimeOptions> options,
        TimeProvider timeProvider,
        ILogger<PortalStateStore> logger)
    {
        _backend = backend;
        _options = options.Value;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    public static string FormatTimestamp(DateTimeOffset utcTime)
    {
        return utcTime.ToOffset(TaipeiOffset).ToString("yyyy-MM-dd HH:mm:ss 'UTC+8'");
    }

    public async Task<BotSyncResponse> ProcessBotSyncAsync(BotSyncRequest request, CancellationToken ct = default)
    {
        await _mutex.WaitAsync(ct);
        try
        {
            var now = _timeProvider.GetUtcNow();
            var metadata = await SafeReadMetadataAsync(ct);

            metadata.LastHeartbeatUtc = now;
            metadata.BotIsConnected = request.IsConnected;
            if (!string.IsNullOrWhiteSpace(request.BotTag))
            {
                metadata.BotTag = request.BotTag.Trim();
            }

            var updatedGuilds = new Dictionary<string, BotGuildSnapshot>(StringComparer.Ordinal);
            foreach (var guild in request.Guilds)
            {
                if (string.IsNullOrWhiteSpace(guild.Id))
                {
                    continue;
                }

                updatedGuilds[guild.Id] = guild;
            }

            metadata.Guilds = updatedGuilds;
            await _backend.WriteRuntimeMetadataAsync(metadata, ct);

            var welcomeStates = await _backend.GetAllGuildStatesAsync(ct);

            foreach (var guild in updatedGuilds.Values)
            {
                if (guild.ActiveWelcome is { } seed)
                {
                    var hasSeedData =
                        seed.Enabled ||
                        !string.IsNullOrWhiteSpace(seed.ChannelId) ||
                        !string.IsNullOrWhiteSpace(seed.RemoveChannelId) ||
                        seed.AppliedVersion.HasValue;

                    if (!welcomeStates.TryGetValue(guild.Id, out var existing) ||
                        (existing.AppliedConfig is null && existing.LatestAttempt is null))
                    {
                        if (hasSeedData)
                        {
                            welcomeStates[guild.Id] = await _backend.SeedGuildIfAbsentAsync(guild.Id, seed, now, ct);
                        }
                    }
                    else
                    {
                        if (string.IsNullOrWhiteSpace(existing.MemberRemoveChannel) &&
                            !string.IsNullOrWhiteSpace(seed.RemoveChannelId))
                        {
                            welcomeStates[guild.Id] = await _backend.SeedGuildIfAbsentAsync(guild.Id, seed, now, ct);
                            existing = welcomeStates[guild.Id];
                        }

                        var currentHighest = Math.Max(
                            existing.AppliedConfig?.Version ?? 0L,
                            existing.LatestAttempt?.Version ?? 0L);

                        if (existing.LatestAttempt is not { Status: ApplyStatus.Pending } &&
                            seed.AppliedVersion.HasValue &&
                            seed.AppliedVersion.Value > currentHighest)
                        {
                            var adopted = await _backend.AdoptNewerBotSlashVersionAsync(guild.Id, seed, now, ct);
                            if (adopted is not null)
                            {
                                welcomeStates[guild.Id] = adopted;
                            }
                        }
                    }
                }
            }

            // Re-read authoritative guild states so any concurrent DB-side update is reflected accurately
            welcomeStates = await _backend.GetAllGuildStatesAsync(ct);

            var directives = new List<PendingWelcomeDirective>();
            var authoritativeApplied = new List<AuthoritativeAppliedWelcomeDto>();

            foreach (var (guildId, welcomeState) in welcomeStates)
            {
                if (!updatedGuilds.ContainsKey(guildId))
                {
                    continue;
                }

                if (welcomeState.LatestAttempt is { Status: ApplyStatus.Pending } pending)
                {
                    directives.Add(new PendingWelcomeDirective
                    {
                        GuildId = guildId,
                        Version = pending.Version,
                        Enabled = pending.Enabled,
                        ChannelId = pending.ChannelId,
                        WelcomeMessage = pending.WelcomeMessage
                    });
                }

                if (welcomeState.AppliedConfig is { } applied)
                {
                    authoritativeApplied.Add(new AuthoritativeAppliedWelcomeDto
                    {
                        GuildId = guildId,
                        Version = applied.Version,
                        Enabled = applied.Enabled,
                        ChannelId = applied.ChannelId,
                        RemoveChannelId = welcomeState.MemberRemoveChannel,
                        WelcomeMessage = applied.WelcomeMessage
                    });
                }
            }

            return new BotSyncResponse
            {
                ServerTimeUtc = now,
                PendingDirectives = directives,
                AuthoritativeApplied = authoritativeApplied
            };
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task<bool> ProcessBotAckAsync(BotAckRequest ack, CancellationToken ct = default)
    {
        await _mutex.WaitAsync(ct);
        try
        {
            var now = _timeProvider.GetUtcNow();
            var reason = string.IsNullOrWhiteSpace(ack.Reason)
                ? "Bot 套用設定時回報未知錯誤"
                : ack.Reason.Trim();

            var transitioned = await _backend.AckWelcomeVersionAtomicAsync(
                ack.GuildId,
                ack.Version,
                ack.Success,
                ack.Success ? null : reason,
                now,
                ct);

            if (!transitioned)
            {
                return false;
            }

            if (!ack.Success)
            {
                var metadata = await SafeReadMetadataAsync(ct);
                var guildName = metadata.Guilds.TryGetValue(ack.GuildId, out var g) ? g.Name : ack.GuildId;
                await _backend.AppendFailureAsync(
                    new ApplyFailureEntry
                    {
                        TimestampUtc = now,
                        GuildId = ack.GuildId,
                        GuildName = guildName,
                        Version = ack.Version,
                        Reason = reason
                    },
                    _options.MaxFailureRecords,
                    ct);
            }

            return true;
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task<GuildWelcomeViewDto> SavePendingWelcomeAsync(
        string guildId,
        string fallbackGuildName,
        SaveWelcomeSettingRequest request,
        string userId,
        CancellationToken ct = default)
    {
        await _mutex.WaitAsync(ct);
        try
        {
            var now = _timeProvider.GetUtcNow();
            var updatedState = await _backend.SavePendingWelcomeAtomicAsync(
                guildId,
                request.Enabled,
                request.ChannelId,
                request.WelcomeMessage,
                userId,
                now,
                ct);

            var metadata = await SafeReadMetadataAsync(ct);
            metadata.Guilds.TryGetValue(guildId, out var guildSnapshot);
            return MapGuildWelcomeView(guildSnapshot, updatedState, guildId, fallbackGuildName);
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task RecordValidationFailureAsync(
        string guildId,
        string fallbackGuildName,
        string reason,
        CancellationToken ct = default)
    {
        await _mutex.WaitAsync(ct);
        try
        {
            var now = _timeProvider.GetUtcNow();
            var metadata = await SafeReadMetadataAsync(ct);
            var guildName = metadata.Guilds.TryGetValue(guildId, out var g) && !string.IsNullOrWhiteSpace(g.Name)
                ? g.Name
                : fallbackGuildName;

            await _backend.AppendFailureAsync(
                new ApplyFailureEntry
                {
                    TimestampUtc = now,
                    GuildId = guildId,
                    GuildName = string.IsNullOrWhiteSpace(guildName) ? guildId : guildName,
                    Version = null,
                    Reason = reason
                },
                _options.MaxFailureRecords,
                ct);
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task<GuildWelcomeViewDto> GetGuildWelcomeViewAsync(
        string guildId,
        string fallbackGuildName,
        IReadOnlyList<GuildChannelInfo>? liveChannelsOverride = null,
        CancellationToken ct = default)
    {
        await _mutex.WaitAsync(ct);
        try
        {
            var metadata = await SafeReadMetadataAsync(ct);
            metadata.Guilds.TryGetValue(guildId, out var guildSnapshot);
            var welcomeState = await _backend.GetGuildStateAsync(guildId, ct);
            return MapGuildWelcomeView(guildSnapshot, welcomeState, guildId, fallbackGuildName, liveChannelsOverride);
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task<IReadOnlyList<BotGuildSnapshot>> GetSyncedGuildsAsync(CancellationToken ct = default)
    {
        await _mutex.WaitAsync(ct);
        try
        {
            var metadata = await SafeReadMetadataAsync(ct);
            return metadata.Guilds.Values
                .OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task<BotGuildSnapshot?> GetSyncedGuildAsync(string guildId, CancellationToken ct = default)
    {
        await _mutex.WaitAsync(ct);
        try
        {
            var metadata = await SafeReadMetadataAsync(ct);
            return metadata.Guilds.TryGetValue(guildId, out var guild) ? guild : null;
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task<OwnerDashboardDto> GetOwnerDashboardAsync(CancellationToken ct = default)
    {
        await _mutex.WaitAsync(ct);
        try
        {
            PortalRuntimeMetadata metadata;
            IReadOnlyList<ApplyFailureEntry> recentFailures;
            try
            {
                metadata = await _backend.ReadRuntimeMetadataAsync(ct);
                recentFailures = await _backend.GetRecentFailuresAsync(_options.MaxFailureRecords, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to read portal state for owner dashboard.");
                return new OwnerDashboardDto
                {
                    ConnectionStatus = "未知",
                    LastHeartbeatDisplay = "尚未回報",
                    ReadOnly = true,
                    DataSourceAvailable = false,
                    GuildCountDisplay = "無法讀取"
                };
            }

            var now = _timeProvider.GetUtcNow();
            string connectionStatus;
            string heartbeatDisplay;

            if (metadata.LastHeartbeatUtc is null)
            {
                connectionStatus = "未知";
                heartbeatDisplay = "尚未回報";
            }
            else
            {
                heartbeatDisplay = FormatTimestamp(metadata.LastHeartbeatUtc.Value);
                var timeout = TimeSpan.FromSeconds(Math.Max(5, _options.HeartbeatTimeoutSeconds));
                var elapsed = now - metadata.LastHeartbeatUtc.Value;

                if (elapsed > timeout || metadata.BotIsConnected is null)
                {
                    connectionStatus = "未知";
                }
                else if (metadata.BotIsConnected.Value)
                {
                    connectionStatus = "已連線";
                }
                else
                {
                    connectionStatus = "離線";
                }
            }

            var guilds = metadata.Guilds.Values
                .OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
                .Select(g => new OwnerGuildItemDto
                {
                    Id = g.Id,
                    Name = g.Name,
                    MemberCount = g.MemberCount
                })
                .ToList();

            var failures = recentFailures
                .OrderByDescending(f => f.TimestampUtc)
                .Select(f => new OwnerFailureItemDto
                {
                    TimestampUtc = f.TimestampUtc,
                    TimestampDisplay = FormatTimestamp(f.TimestampUtc),
                    GuildId = f.GuildId,
                    GuildName = string.IsNullOrWhiteSpace(f.GuildName) ? f.GuildId : f.GuildName,
                    Version = f.Version,
                    Reason = f.Reason
                })
                .ToList();

            var guildCountDisplay = metadata.LastHeartbeatUtc is null
                ? "未知"
                : guilds.Count.ToString();

            return new OwnerDashboardDto
            {
                ConnectionStatus = connectionStatus,
                LastHeartbeatDisplay = heartbeatDisplay,
                LastHeartbeatUtc = metadata.LastHeartbeatUtc,
                BotTag = metadata.BotTag,
                ReadOnly = true,
                DataSourceAvailable = true,
                GuildCountDisplay = guildCountDisplay,
                JoinedGuilds = guilds,
                RecentFailures = failures
            };
        }
        finally
        {
            _mutex.Release();
        }
    }

    private async Task<PortalRuntimeMetadata> SafeReadMetadataAsync(CancellationToken ct)
    {
        try
        {
            return await _backend.ReadRuntimeMetadataAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read runtime metadata; using empty runtime snapshot.");
            return new PortalRuntimeMetadata();
        }
    }

    private static GuildWelcomeViewDto MapGuildWelcomeView(
        BotGuildSnapshot? guildSnapshot,
        GuildWelcomeState? welcomeState,
        string guildId,
        string fallbackGuildName,
        IReadOnlyList<GuildChannelInfo>? liveChannelsOverride = null)
    {
        var sourceChannels = liveChannelsOverride ?? (IReadOnlyList<GuildChannelInfo>?)guildSnapshot?.Channels ?? [];
        var channelLookup = sourceChannels.ToDictionary(c => c.Id, c => c.Name, StringComparer.Ordinal);

        var sendableChannels = sourceChannels
            .Where(c => c.CanSendWelcomeMessage)
            .Select(c => new GuildChannelOptionDto
            {
                Id = c.Id,
                Name = c.Name
            })
            .ToList();

        WelcomeConfigDto? appliedDto = null;
        if (welcomeState?.AppliedConfig is { } applied)
        {
            channelLookup.TryGetValue(applied.ChannelId, out var chName);
            appliedDto = new WelcomeConfigDto
            {
                Version = applied.Version,
                Enabled = applied.Enabled,
                ChannelId = applied.ChannelId,
                ChannelName = chName ?? string.Empty,
                WelcomeMessage = applied.WelcomeMessage,
                UpdatedAtDisplay = FormatTimestamp(applied.UpdatedAtUtc)
            };
        }

        WelcomeAttemptDto? attemptDto = null;
        var currentStatusText = "尚未設定";
        if (welcomeState?.LatestAttempt is { } attempt)
        {
            currentStatusText = ApplyStatusFormatter.ToDisplayText(attempt.Status);
            attemptDto = new WelcomeAttemptDto
            {
                Version = attempt.Version,
                Enabled = attempt.Enabled,
                ChannelId = attempt.ChannelId,
                WelcomeMessage = attempt.WelcomeMessage,
                Status = attempt.Status.ToString(),
                StatusText = currentStatusText,
                FailureReason = attempt.FailureReason,
                UpdatedAtDisplay = FormatTimestamp(attempt.UpdatedAtUtc)
            };
        }
        else if (appliedDto is not null)
        {
            currentStatusText = ApplyStatusFormatter.ToDisplayText(ApplyStatus.Applied);
        }

        return new GuildWelcomeViewDto
        {
            GuildId = guildId,
            GuildName = guildSnapshot?.Name ?? fallbackGuildName,
            SendableChannels = sendableChannels,
            AppliedConfig = appliedDto,
            LatestAttempt = attemptDto,
            CurrentStatusText = currentStatusText
        };
    }
}
