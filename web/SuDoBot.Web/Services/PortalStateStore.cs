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

            var welcomeStates = await _backend.GetAllGuildStatesAsync(ct);
            var updatedGuilds = new Dictionary<string, BotGuildSnapshot>(StringComparer.Ordinal);

            foreach (var guild in request.Guilds)
            {
                if (string.IsNullOrWhiteSpace(guild.Id))
                {
                    continue;
                }

                updatedGuilds[guild.Id] = guild;
                var mutatedState = ReconcileGuildSeed(welcomeStates, guild, now);
                if (mutatedState is not null)
                {
                    welcomeStates[guild.Id] = mutatedState;
                    await _backend.UpsertGuildStateAsync(mutatedState, ct);
                }
            }

            metadata.Guilds = updatedGuilds;
            await _backend.WriteRuntimeMetadataAsync(metadata, ct);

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
            var welcomeState = await _backend.GetGuildStateAsync(ack.GuildId, ct);
            if (welcomeState?.LatestAttempt is null || welcomeState.LatestAttempt.Version != ack.Version)
            {
                return false;
            }

            var attempt = welcomeState.LatestAttempt;
            if (ack.Success)
            {
                attempt.Status = ApplyStatus.Applied;
                attempt.FailureReason = null;
                attempt.UpdatedAtUtc = now;

                welcomeState.AppliedConfig = new WelcomeSettingSnapshot
                {
                    Version = attempt.Version,
                    Enabled = attempt.Enabled,
                    ChannelId = attempt.ChannelId,
                    WelcomeMessage = attempt.WelcomeMessage,
                    UpdatedAtUtc = now,
                    UpdatedByUserId = attempt.UpdatedByUserId
                };

                await _backend.UpsertGuildStateAsync(welcomeState, ct);
            }
            else
            {
                var reason = string.IsNullOrWhiteSpace(ack.Reason)
                    ? "Bot 套用設定時回報未知錯誤"
                    : ack.Reason.Trim();

                attempt.Status = ApplyStatus.Failed;
                attempt.FailureReason = reason;
                attempt.UpdatedAtUtc = now;

                // AppliedConfig is deliberately preserved untouched so the previous valid config stays active.
                await _backend.UpsertGuildStateAsync(welcomeState, ct);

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
            var welcomeState = await _backend.GetGuildStateAsync(guildId, ct)
                ?? new GuildWelcomeState
                {
                    GuildId = guildId,
                    NextVersion = 1
                };

            var version = welcomeState.NextVersion++;
            var normalizedMessage = string.IsNullOrWhiteSpace(request.WelcomeMessage)
                ? (welcomeState.AppliedConfig?.WelcomeMessage ?? "Welcome {user}!")
                : request.WelcomeMessage.Trim();
            var normalizedChannel = request.Enabled ? request.ChannelId.Trim() : string.Empty;

            welcomeState.LatestAttempt = new WelcomeAttemptRecord
            {
                Version = version,
                Enabled = request.Enabled,
                ChannelId = normalizedChannel,
                WelcomeMessage = normalizedMessage,
                Status = ApplyStatus.Pending,
                FailureReason = null,
                UpdatedAtUtc = now,
                UpdatedByUserId = userId
            };

            await _backend.UpsertGuildStateAsync(welcomeState, ct);

            var metadata = await SafeReadMetadataAsync(ct);
            metadata.Guilds.TryGetValue(guildId, out var guildSnapshot);
            return MapGuildWelcomeView(guildSnapshot, welcomeState, guildId, fallbackGuildName);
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
                    ReadOnly = true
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

            return new OwnerDashboardDto
            {
                ConnectionStatus = connectionStatus,
                LastHeartbeatDisplay = heartbeatDisplay,
                LastHeartbeatUtc = metadata.LastHeartbeatUtc,
                BotTag = metadata.BotTag,
                ReadOnly = true,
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

    /// <summary>
    /// Seeds persistence when a guild has no stored record yet, or adopts an explicit newer version
    /// reported by a Bot slash-command update. Never allows an unversioned/stale local Bot file
    /// (e.g. after ephemeral container restart) to overwrite an already persisted AppliedConfig!
    /// </summary>
    private static GuildWelcomeState? ReconcileGuildSeed(
        Dictionary<string, GuildWelcomeState> welcomeStates,
        BotGuildSnapshot guild,
        DateTimeOffset now)
    {
        if (guild.ActiveWelcome is null)
        {
            return null;
        }

        var seed = guild.ActiveWelcome;
        var hasSeedData =
            seed.Enabled ||
            !string.IsNullOrWhiteSpace(seed.ChannelId) ||
            !string.IsNullOrWhiteSpace(seed.RemoveChannelId) ||
            seed.AppliedVersion.HasValue;

        if (!welcomeStates.TryGetValue(guild.Id, out var existing))
        {
            if (!hasSeedData)
            {
                return null;
            }

            var initialVersion = Math.Max(1L, seed.AppliedVersion ?? 1L);
            var msg = string.IsNullOrWhiteSpace(seed.WelcomeMessage) ? "Welcome {user}!" : seed.WelcomeMessage;
            return new GuildWelcomeState
            {
                GuildId = guild.Id,
                NextVersion = initialVersion + 1,
                MemberRemoveChannel = seed.RemoveChannelId ?? string.Empty,
                AppliedConfig = new WelcomeSettingSnapshot
                {
                    Version = initialVersion,
                    Enabled = seed.Enabled,
                    ChannelId = seed.ChannelId ?? string.Empty,
                    WelcomeMessage = msg,
                    UpdatedAtUtc = now,
                    UpdatedByUserId = "bot-seed"
                },
                LatestAttempt = new WelcomeAttemptRecord
                {
                    Version = initialVersion,
                    Enabled = seed.Enabled,
                    ChannelId = seed.ChannelId ?? string.Empty,
                    WelcomeMessage = msg,
                    Status = ApplyStatus.Applied,
                    UpdatedAtUtc = now,
                    UpdatedByUserId = "bot-seed"
                }
            };
        }

        // Do not overwrite Pending or Failed attempts during background sync!
        if (existing.LatestAttempt is { Status: ApplyStatus.Pending or ApplyStatus.Failed })
        {
            return null;
        }

        // Only adopt a Bot-reported welcome config if Bot explicitly carries a strictly newer AppliedVersion
        // (e.g. bumped by a Discord slash command). Stale or unversioned local JSON after container restart is ignored!
        var currentAppliedVer = existing.AppliedConfig?.Version ?? 0L;
        var mutated = false;

        if (!string.IsNullOrWhiteSpace(seed.RemoveChannelId) &&
            string.IsNullOrWhiteSpace(existing.MemberRemoveChannel))
        {
            existing.MemberRemoveChannel = seed.RemoveChannelId.Trim();
            mutated = true;
        }

        if (seed.AppliedVersion.HasValue && seed.AppliedVersion.Value > currentAppliedVer)
        {
            var incomingMsg = string.IsNullOrWhiteSpace(seed.WelcomeMessage) ? "Welcome {user}!" : seed.WelcomeMessage;
            var incomingChannel = seed.ChannelId ?? string.Empty;
            var newVersion = Math.Max(seed.AppliedVersion.Value, existing.NextVersion);
            existing.NextVersion = newVersion + 1;
            existing.MemberRemoveChannel = !string.IsNullOrWhiteSpace(seed.RemoveChannelId)
                ? seed.RemoveChannelId
                : existing.MemberRemoveChannel;
            existing.AppliedConfig = new WelcomeSettingSnapshot
            {
                Version = newVersion,
                Enabled = seed.Enabled,
                ChannelId = incomingChannel,
                WelcomeMessage = incomingMsg,
                UpdatedAtUtc = now,
                UpdatedByUserId = "bot-slash-sync"
            };
            existing.LatestAttempt = new WelcomeAttemptRecord
            {
                Version = newVersion,
                Enabled = seed.Enabled,
                ChannelId = incomingChannel,
                WelcomeMessage = incomingMsg,
                Status = ApplyStatus.Applied,
                UpdatedAtUtc = now,
                UpdatedByUserId = "bot-slash-sync"
            };
            mutated = true;
        }

        return mutated ? existing : null;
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
