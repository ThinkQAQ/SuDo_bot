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
                    var hasWelcomeSeed =
                        seed.Enabled ||
                        !string.IsNullOrWhiteSpace(seed.ChannelId) ||
                        seed.AppliedVersion.HasValue;
                    var isOfflineSlashLeave = string.Equals(seed.LeaveUpdatedBy, "discord-slash", StringComparison.Ordinal);
                    var hasLegacyLeaveSeed =
                        !string.IsNullOrWhiteSpace(seed.RemoveChannelId) &&
                        (!seed.LeaveAppliedVersion.HasValue || isOfflineSlashLeave);

                    if (!welcomeStates.TryGetValue(guild.Id, out var existing))
                    {
                        if (hasWelcomeSeed || hasLegacyLeaveSeed)
                        {
                            welcomeStates[guild.Id] = await _backend.SeedGuildIfAbsentAsync(guild.Id, seed, now, ct);
                            existing = welcomeStates[guild.Id];
                        }
                        else if (isOfflineSlashLeave && seed.LeaveAppliedVersion.HasValue)
                        {
                            var adoptedInitialLeave = await _backend.AdoptNewerBotLeaveVersionAsync(guild.Id, seed, now, ct);
                            if (adoptedInitialLeave is not null)
                            {
                                welcomeStates[guild.Id] = adoptedInitialLeave;
                                existing = adoptedInitialLeave;
                            }
                        }
                    }
                    else
                    {
                        if (existing.AppliedConfig is null &&
                            existing.LatestAttempt is null &&
                            hasWelcomeSeed)
                        {
                            welcomeStates[guild.Id] = await _backend.SeedGuildIfAbsentAsync(guild.Id, seed, now, ct);
                            existing = welcomeStates[guild.Id];
                        }
                        else if (string.IsNullOrWhiteSpace(existing.MemberRemoveChannel) &&
                                 existing.AppliedLeaveConfig is null &&
                                 existing.LatestLeaveAttempt is null &&
                                 hasLegacyLeaveSeed)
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
                                existing = adopted;
                            }
                        }
                    }

                    if (existing is not null &&
                        isOfflineSlashLeave &&
                        existing.LatestLeaveAttempt is not { Status: ApplyStatus.Pending } &&
                        seed.LeaveAppliedVersion.HasValue)
                    {
                        var currentLeaveHighest = Math.Max(
                            existing.AppliedLeaveConfig?.Version ?? 0L,
                            existing.LatestLeaveAttempt?.Version ?? 0L);
                        if (seed.LeaveAppliedVersion.Value > currentLeaveHighest)
                        {
                            var adoptedLeave = await _backend.AdoptNewerBotLeaveVersionAsync(guild.Id, seed, now, ct);
                            if (adoptedLeave is not null)
                            {
                                welcomeStates[guild.Id] = adoptedLeave;
                            }
                        }
                    }
                }
            }

            // Re-read authoritative guild states so any concurrent DB-side update is reflected accurately
            welcomeStates = await _backend.GetAllGuildStatesAsync(ct);

            var directives = new List<PendingWelcomeDirective>();
            var authoritativeApplied = new List<AuthoritativeAppliedWelcomeDto>();
            var pendingLeaveDirectives = new List<PendingLeaveDirective>();
            var authoritativeLeave = new List<AuthoritativeAppliedLeaveDto>();

            foreach (var guildId in updatedGuilds.Keys)
            {
                if (welcomeStates.TryGetValue(guildId, out var welcomeState))
                {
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

                    if (welcomeState.LatestLeaveAttempt is { Status: ApplyStatus.Pending } pendingLeave)
                    {
                        pendingLeaveDirectives.Add(new PendingLeaveDirective
                        {
                            GuildId = guildId,
                            Version = pendingLeave.Version,
                            Enabled = pendingLeave.Enabled,
                            ChannelId = pendingLeave.ChannelId
                        });
                    }

                    if (welcomeState.AppliedLeaveConfig is { } appliedLeave)
                    {
                        authoritativeLeave.Add(new AuthoritativeAppliedLeaveDto
                        {
                            GuildId = guildId,
                            HasAppliedConfig = true,
                            Version = appliedLeave.Version,
                            Enabled = appliedLeave.Enabled,
                            ChannelId = appliedLeave.Enabled ? appliedLeave.ChannelId : string.Empty
                        });
                    }
                    else if (!string.IsNullOrWhiteSpace(welcomeState.MemberRemoveChannel))
                    {
                        var legacyCh = welcomeState.MemberRemoveChannel.Trim();
                        authoritativeLeave.Add(new AuthoritativeAppliedLeaveDto
                        {
                            GuildId = guildId,
                            HasAppliedConfig = true,
                            Version = 1,
                            Enabled = true,
                            ChannelId = legacyCh
                        });
                    }
                    else
                    {
                        authoritativeLeave.Add(new AuthoritativeAppliedLeaveDto
                        {
                            GuildId = guildId,
                            HasAppliedConfig = false,
                            Version = 0,
                            Enabled = false,
                            ChannelId = string.Empty
                        });
                    }
                }
                else
                {
                    authoritativeLeave.Add(new AuthoritativeAppliedLeaveDto
                    {
                        GuildId = guildId,
                        HasAppliedConfig = false,
                        Version = 0,
                        Enabled = false,
                        ChannelId = string.Empty
                    });
                }
            }

            var pendingMsgDirectives = new List<PendingMessageLogDirective>();
            var authoritativeMsgLogs = new List<AuthoritativeAppliedMessageLogDto>();
            var msgStates = await TryGetAllMessageLogStatesForSyncAsync(ct);
            if (msgStates is not null)
            {
                foreach (var guild in updatedGuilds.Values)
                {
                    if (guild.ActiveMessageLog is { } msgSeed)
                    {
                        var isOfflineSlashMsg = string.Equals(msgSeed.UpdatedBy, "discord-slash", StringComparison.Ordinal);
                        var hasLegacyOrSlashMsgSeed =
                            (!string.IsNullOrWhiteSpace(msgSeed.EditChannelId) ||
                             !string.IsNullOrWhiteSpace(msgSeed.DeleteChannelId) ||
                             msgSeed.IgnoredChannelIds.Count > 0 ||
                             isOfflineSlashMsg) &&
                            (!msgSeed.AppliedVersion.HasValue || isOfflineSlashMsg);

                        if (!msgStates.TryGetValue(guild.Id, out var existingMsg) ||
                            (existingMsg.AppliedConfig is null && existingMsg.LatestAttempt is null))
                        {
                            if (hasLegacyOrSlashMsgSeed)
                            {
                                msgStates[guild.Id] = await _backend.SeedMessageLogIfAbsentAsync(guild.Id, msgSeed, now, ct);
                            }
                        }
                        else if (isOfflineSlashMsg &&
                                 existingMsg.LatestAttempt is not { Status: ApplyStatus.Pending } &&
                                 msgSeed.AppliedVersion.HasValue)
                        {
                            var currentMsgHighest = Math.Max(
                                existingMsg.AppliedConfig?.Version ?? 0L,
                                existingMsg.LatestAttempt?.Version ?? 0L);
                            if (msgSeed.AppliedVersion.Value > currentMsgHighest)
                            {
                                var adoptedMsg = await _backend.AdoptNewerBotMessageLogVersionAsync(guild.Id, msgSeed, now, ct);
                                if (adoptedMsg is not null)
                                {
                                    msgStates[guild.Id] = adoptedMsg;
                                }
                            }
                        }
                    }
                }

                msgStates = await TryGetAllMessageLogStatesForSyncAsync(ct) ?? msgStates;
                foreach (var guildId in updatedGuilds.Keys)
                {
                    if (msgStates.TryGetValue(guildId, out var msgState))
                    {
                        if (msgState.LatestAttempt is { Status: ApplyStatus.Pending } pendingMsg)
                        {
                            pendingMsgDirectives.Add(new PendingMessageLogDirective
                            {
                                GuildId = guildId,
                                Version = pendingMsg.Version,
                                EditChannelId = pendingMsg.EditChannelId,
                                DeleteChannelId = pendingMsg.DeleteChannelId,
                                IgnoredChannelIds = [..pendingMsg.IgnoredChannelIds]
                            });
                        }

                        if (msgState.AppliedConfig is { } appliedMsg)
                        {
                            authoritativeMsgLogs.Add(new AuthoritativeAppliedMessageLogDto
                            {
                                GuildId = guildId,
                                HasAppliedConfig = true,
                                Version = appliedMsg.Version,
                                EditChannelId = appliedMsg.EditChannelId,
                                DeleteChannelId = appliedMsg.DeleteChannelId,
                                IgnoredChannelIds = [..appliedMsg.IgnoredChannelIds]
                            });
                        }
                        else
                        {
                            authoritativeMsgLogs.Add(new AuthoritativeAppliedMessageLogDto
                            {
                                GuildId = guildId,
                                HasAppliedConfig = false,
                                Version = 0,
                                EditChannelId = string.Empty,
                                DeleteChannelId = string.Empty,
                                IgnoredChannelIds = []
                            });
                        }
                    }
                    else
                    {
                        authoritativeMsgLogs.Add(new AuthoritativeAppliedMessageLogDto
                        {
                            GuildId = guildId,
                            HasAppliedConfig = false,
                            Version = 0,
                            EditChannelId = string.Empty,
                            DeleteChannelId = string.Empty,
                            IgnoredChannelIds = []
                        });
                    }
                }
            }

            return new BotSyncResponse
            {
                ServerTimeUtc = now,
                PendingDirectives = directives,
                AuthoritativeApplied = authoritativeApplied,
                PendingLeaveDirectives = pendingLeaveDirectives,
                AuthoritativeLeave = authoritativeLeave,
                PendingMessageLogDirectives = pendingMsgDirectives,
                AuthoritativeMessageLogs = authoritativeMsgLogs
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
            var kind = (ack.Kind ?? "welcome").Trim().ToLowerInvariant();
            var defaultReason = kind switch
            {
                "leave" => "Bot 套用離開通知設定時回報未知錯誤",
                "message_logs" => "Bot 套用訊息紀錄設定時回報未知錯誤",
                _ => "Bot 套用設定時回報未知錯誤"
            };
            var reason = string.IsNullOrWhiteSpace(ack.Reason)
                ? defaultReason
                : ack.Reason.Trim();

            var transitioned = kind switch
            {
                "leave" => await _backend.AckLeaveVersionAtomicAsync(
                    ack.GuildId,
                    ack.Version,
                    ack.Success,
                    ack.Success ? null : reason,
                    now,
                    ct),
                "message_logs" => await _backend.AckMessageLogVersionAtomicAsync(
                    ack.GuildId,
                    ack.Version,
                    ack.Success,
                    ack.Success ? null : reason,
                    now,
                    ct),
                _ => await _backend.AckWelcomeVersionAtomicAsync(
                    ack.GuildId,
                    ack.Version,
                    ack.Success,
                    ack.Success ? null : reason,
                    now,
                    ct)
            };

            if (!transitioned)
            {
                return false;
            }

            if (!ack.Success)
            {
                var metadata = await SafeReadMetadataAsync(ct);
                var guildName = metadata.Guilds.TryGetValue(ack.GuildId, out var g) ? g.Name : ack.GuildId;
                var labeledReason = kind switch
                {
                    "leave" => $"[離開通知] {reason}",
                    "message_logs" => $"[訊息紀錄] {reason}",
                    _ => reason
                };
                await _backend.AppendFailureAsync(
                    new ApplyFailureEntry
                    {
                        TimestampUtc = now,
                        GuildId = ack.GuildId,
                        GuildName = guildName,
                        Version = ack.Version,
                        Reason = labeledReason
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
            var botStatus = ResolveBotConnectionStatus(metadata, now);
            return MapGuildWelcomeView(guildSnapshot, updatedState, guildId, fallbackGuildName, botStatus);
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task<GuildLeaveViewDto> SavePendingLeaveAsync(
        string guildId,
        string fallbackGuildName,
        SaveLeaveSettingRequest request,
        string userId,
        CancellationToken ct = default)
    {
        await _mutex.WaitAsync(ct);
        try
        {
            var now = _timeProvider.GetUtcNow();
            var updatedState = await _backend.SavePendingLeaveAtomicAsync(
                guildId,
                request.Enabled,
                request.ChannelId,
                userId,
                now,
                ct);

            var metadata = await SafeReadMetadataAsync(ct);
            metadata.Guilds.TryGetValue(guildId, out var guildSnapshot);
            var botStatus = ResolveBotConnectionStatus(metadata, now);
            return MapGuildLeaveView(guildSnapshot, updatedState, guildId, fallbackGuildName, botStatus);
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task<GuildMessageLogViewDto> SavePendingMessageLogAsync(
        string guildId,
        string fallbackGuildName,
        SaveMessageLogSettingRequest request,
        string userId,
        CancellationToken ct = default)
    {
        await _mutex.WaitAsync(ct);
        try
        {
            var now = _timeProvider.GetUtcNow();
            var updatedState = await _backend.SavePendingMessageLogAtomicAsync(
                guildId,
                request.EditChannelId,
                request.DeleteChannelId,
                ChannelListNormalizer.Normalize(request.IgnoredChannelIds),
                userId,
                now,
                ct);

            var metadata = await SafeReadMetadataAsync(ct);
            metadata.Guilds.TryGetValue(guildId, out var guildSnapshot);
            var botStatus = ResolveBotConnectionStatus(metadata, now);
            return MapGuildMessageLogView(guildSnapshot, updatedState, guildId, fallbackGuildName, botStatus);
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
            var now = _timeProvider.GetUtcNow();
            var metadata = await SafeReadMetadataAsync(ct);
            metadata.Guilds.TryGetValue(guildId, out var guildSnapshot);
            var botStatus = ResolveBotConnectionStatus(metadata, now);
            var welcomeState = await _backend.GetGuildStateAsync(guildId, ct);
            return MapGuildWelcomeView(guildSnapshot, welcomeState, guildId, fallbackGuildName, botStatus, liveChannelsOverride);
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task<GuildLeaveViewDto> GetGuildLeaveViewAsync(
        string guildId,
        string fallbackGuildName,
        IReadOnlyList<GuildChannelInfo>? liveChannelsOverride = null,
        CancellationToken ct = default)
    {
        await _mutex.WaitAsync(ct);
        try
        {
            var now = _timeProvider.GetUtcNow();
            var metadata = await SafeReadMetadataAsync(ct);
            metadata.Guilds.TryGetValue(guildId, out var guildSnapshot);
            var botStatus = ResolveBotConnectionStatus(metadata, now);
            var welcomeState = await _backend.GetGuildStateAsync(guildId, ct);
            return MapGuildLeaveView(guildSnapshot, welcomeState, guildId, fallbackGuildName, botStatus, liveChannelsOverride);
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task<GuildMessageLogViewDto> GetGuildMessageLogViewAsync(
        string guildId,
        string fallbackGuildName,
        IReadOnlyList<GuildChannelInfo>? liveChannelsOverride = null,
        CancellationToken ct = default)
    {
        await _mutex.WaitAsync(ct);
        try
        {
            var now = _timeProvider.GetUtcNow();
            var metadata = await SafeReadMetadataAsync(ct);
            metadata.Guilds.TryGetValue(guildId, out var guildSnapshot);
            var botStatus = ResolveBotConnectionStatus(metadata, now);
            var msgState = await _backend.GetMessageLogStateAsync(guildId, ct);
            return MapGuildMessageLogView(guildSnapshot, msgState, guildId, fallbackGuildName, botStatus, liveChannelsOverride);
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
            var connectionStatus = ResolveBotConnectionStatus(metadata, now);
            var heartbeatDisplay = metadata.LastHeartbeatUtc is null
                ? "尚未回報"
                : FormatTimestamp(metadata.LastHeartbeatUtc.Value);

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

    private string ResolveBotConnectionStatus(PortalRuntimeMetadata metadata, DateTimeOffset nowUtc)
    {
        if (metadata.LastHeartbeatUtc is null || metadata.BotIsConnected is null)
        {
            return "未知";
        }

        var timeout = TimeSpan.FromSeconds(Math.Max(5, _options.HeartbeatTimeoutSeconds));
        if (nowUtc - metadata.LastHeartbeatUtc.Value > timeout)
        {
            return "未知";
        }

        return metadata.BotIsConnected.Value ? "已連線" : "離線";
    }

    private async Task<Dictionary<string, GuildMessageLogState>?> TryGetAllMessageLogStatesForSyncAsync(CancellationToken ct)
    {
        try
        {
            return await _backend.GetAllMessageLogStatesAsync(ct);
        }
        catch (SupabaseUpstreamException ex) when (ex.UpstreamStatusCode == 404)
        {
            _logger.LogWarning(
                "Message log table not yet available during bot sync (UpstreamStatus=404, UpstreamCode={Code}). Continuing welcome/leave sync.",
                ex.UpstreamErrorCode ?? "-");
            return null;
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
        string botConnectionStatus,
        IReadOnlyList<GuildChannelInfo>? liveChannelsOverride = null)
    {
        var sourceChannels = liveChannelsOverride ?? (IReadOnlyList<GuildChannelInfo>?)guildSnapshot?.Channels ?? [];
        var channelLookup = sourceChannels.ToDictionary(c => c.Id, c => c.Name, StringComparer.Ordinal);

        var allTextChannels = sourceChannels
            .Select(c => new GuildChannelOptionDto { Id = c.Id, Name = c.Name })
            .ToList();

        var sendableChannels = sourceChannels
            .Where(c => c.CanSendWelcomeMessage)
            .Select(c => new GuildChannelOptionDto { Id = c.Id, Name = c.Name })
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

        var leaveView = MapGuildLeaveView(
            guildSnapshot,
            welcomeState,
            guildId,
            fallbackGuildName,
            botConnectionStatus,
            liveChannelsOverride);

        return new GuildWelcomeViewDto
        {
            GuildId = guildId,
            GuildName = guildSnapshot?.Name ?? fallbackGuildName,
            BotConnectionStatus = botConnectionStatus,
            SendableChannels = sendableChannels,
            AllTextChannels = allTextChannels,
            AppliedConfig = appliedDto,
            LatestAttempt = attemptDto,
            CurrentStatusText = currentStatusText,
            Leave = leaveView
        };
    }

    private static GuildLeaveViewDto MapGuildLeaveView(
        BotGuildSnapshot? guildSnapshot,
        GuildWelcomeState? welcomeState,
        string guildId,
        string fallbackGuildName,
        string botConnectionStatus,
        IReadOnlyList<GuildChannelInfo>? liveChannelsOverride = null)
    {
        var sourceChannels = liveChannelsOverride ?? (IReadOnlyList<GuildChannelInfo>?)guildSnapshot?.Channels ?? [];
        var channelLookup = sourceChannels.ToDictionary(c => c.Id, c => c.Name, StringComparer.Ordinal);
        var sendableChannels = sourceChannels
            .Where(c => c.CanSendWelcomeMessage)
            .Select(c => new GuildChannelOptionDto { Id = c.Id, Name = c.Name })
            .ToList();

        LeaveConfigDto? appliedDto = null;
        if (welcomeState?.AppliedLeaveConfig is { } appliedLeave)
        {
            channelLookup.TryGetValue(appliedLeave.ChannelId, out var chName);
            appliedDto = new LeaveConfigDto
            {
                Version = appliedLeave.Version,
                Enabled = appliedLeave.Enabled,
                ChannelId = appliedLeave.Enabled ? appliedLeave.ChannelId : string.Empty,
                ChannelName = chName ?? string.Empty,
                UpdatedAtDisplay = FormatTimestamp(appliedLeave.UpdatedAtUtc)
            };
        }
        else if (!string.IsNullOrWhiteSpace(welcomeState?.MemberRemoveChannel))
        {
            var remId = welcomeState!.MemberRemoveChannel.Trim();
            channelLookup.TryGetValue(remId, out var chName);
            appliedDto = new LeaveConfigDto
            {
                Version = 1,
                Enabled = true,
                ChannelId = remId,
                ChannelName = chName ?? string.Empty,
                UpdatedAtDisplay = "既有設定"
            };
        }

        LeaveAttemptDto? attemptDto = null;
        var currentStatusText = "尚未設定";
        if (welcomeState?.LatestLeaveAttempt is { } leaveAttempt)
        {
            currentStatusText = ApplyStatusFormatter.ToDisplayText(leaveAttempt.Status);
            attemptDto = new LeaveAttemptDto
            {
                Version = leaveAttempt.Version,
                Enabled = leaveAttempt.Enabled,
                ChannelId = leaveAttempt.Enabled ? leaveAttempt.ChannelId : string.Empty,
                Status = leaveAttempt.Status.ToString(),
                StatusText = currentStatusText,
                FailureReason = leaveAttempt.FailureReason,
                UpdatedAtDisplay = FormatTimestamp(leaveAttempt.UpdatedAtUtc)
            };
        }
        else if (appliedDto is not null)
        {
            currentStatusText = ApplyStatusFormatter.ToDisplayText(ApplyStatus.Applied);
        }

        return new GuildLeaveViewDto
        {
            GuildId = guildId,
            GuildName = guildSnapshot?.Name ?? fallbackGuildName,
            BotConnectionStatus = botConnectionStatus,
            SendableChannels = sendableChannels,
            AppliedConfig = appliedDto,
            LatestAttempt = attemptDto,
            CurrentStatusText = currentStatusText
        };
    }

    private static GuildMessageLogViewDto MapGuildMessageLogView(
        BotGuildSnapshot? guildSnapshot,
        GuildMessageLogState? msgState,
        string guildId,
        string fallbackGuildName,
        string botConnectionStatus,
        IReadOnlyList<GuildChannelInfo>? liveChannelsOverride = null)
    {
        var sourceChannels = liveChannelsOverride ?? (IReadOnlyList<GuildChannelInfo>?)guildSnapshot?.Channels ?? [];
        var channelLookup = sourceChannels.ToDictionary(c => c.Id, c => c.Name, StringComparer.Ordinal);

        var allTextChannels = sourceChannels
            .Select(c => new GuildChannelOptionDto { Id = c.Id, Name = c.Name })
            .ToList();

        var sendableChannels = sourceChannels
            .Where(c => c.CanSendWelcomeMessage)
            .Select(c => new GuildChannelOptionDto { Id = c.Id, Name = c.Name })
            .ToList();

        MessageLogConfigDto? appliedDto = null;
        if (msgState?.AppliedConfig is { } applied)
        {
            channelLookup.TryGetValue(applied.EditChannelId, out var editName);
            channelLookup.TryGetValue(applied.DeleteChannelId, out var delName);
            var normalizedIgnored = ChannelListNormalizer.Normalize(applied.IgnoredChannelIds);
            var ignoredOptions = normalizedIgnored
                .Select(id => new GuildChannelOptionDto
                {
                    Id = id,
                    Name = channelLookup.TryGetValue(id, out var nm) ? nm : string.Empty
                })
                .ToList();

            appliedDto = new MessageLogConfigDto
            {
                Version = applied.Version,
                EditChannelId = applied.EditChannelId,
                EditChannelName = editName ?? string.Empty,
                DeleteChannelId = applied.DeleteChannelId,
                DeleteChannelName = delName ?? string.Empty,
                IgnoredChannelIds = normalizedIgnored,
                IgnoredChannels = ignoredOptions,
                UpdatedAtDisplay = FormatTimestamp(applied.UpdatedAtUtc)
            };
        }

        MessageLogAttemptDto? attemptDto = null;
        var currentStatusText = "尚未設定";
        if (msgState?.LatestAttempt is { } attempt)
        {
            currentStatusText = ApplyStatusFormatter.ToDisplayText(attempt.Status);
            attemptDto = new MessageLogAttemptDto
            {
                Version = attempt.Version,
                EditChannelId = attempt.EditChannelId,
                DeleteChannelId = attempt.DeleteChannelId,
                IgnoredChannelIds = ChannelListNormalizer.Normalize(attempt.IgnoredChannelIds),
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

        return new GuildMessageLogViewDto
        {
            GuildId = guildId,
            GuildName = guildSnapshot?.Name ?? fallbackGuildName,
            BotConnectionStatus = botConnectionStatus,
            SendableChannels = sendableChannels,
            AllTextChannels = allTextChannels,
            AppliedConfig = appliedDto,
            LatestAttempt = attemptDto,
            CurrentStatusText = currentStatusText
        };
    }
}
