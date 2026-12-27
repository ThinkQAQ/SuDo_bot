using Microsoft.Extensions.Options;
using SuDoBot.Web.Configuration;
using SuDoBot.Web.Models;

namespace SuDoBot.Web.Services;

public sealed class TicketLookupValidationException : Exception
{
    public int StatusCode { get; }

    public TicketLookupValidationException(int statusCode, string message)
        : base(message)
    {
        StatusCode = statusCode;
    }
}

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

            var pendingTicketPanelDirectives = new List<PendingTicketPanelDirective>();
            var ticketStates = await TryGetAllTicketSettingsStatesForSyncAsync(ct);
            if (ticketStates is not null)
            {
                foreach (var guild in updatedGuilds.Values)
                {
                    if (guild.LiveChannelIds.Count > 0)
                    {
                        await TrySyncTicketChannelPresenceForSyncAsync(guild.Id, guild.LiveChannelIds, now, ct);
                    }
                }

                foreach (var guildId in updatedGuilds.Keys)
                {
                    if (ticketStates.TryGetValue(guildId, out var ticketState) &&
                        ticketState.PublishVersion.HasValue &&
                        string.Equals(ticketState.PublishStatus, "Pending", StringComparison.OrdinalIgnoreCase))
                    {
                        pendingTicketPanelDirectives.Add(new PendingTicketPanelDirective
                        {
                            GuildId = guildId,
                            PublishVersion = ticketState.PublishVersion.Value,
                            RequestedAtUtc = ticketState.PublishUpdatedAtUtc,
                            PanelLocale = ticketState.PanelLocale,
                            PanelTitle = ticketState.PanelTitle,
                            PanelDescription = ticketState.PanelDescription,
                            PanelChannelId = ticketState.PanelChannelId,
                            OpenCategoryId = ticketState.OpenCategoryId,
                            ArchiveCategoryId = ticketState.ArchiveCategoryId,
                            SupportRoleIds = [..ticketState.SupportRoleIds],
                            Categories = ticketState.Categories
                                .Select(c => new TicketCategoryDto
                                {
                                    CategoryId = c.CategoryId,
                                    Name = c.Name,
                                    Description = c.Description,
                                    Enabled = c.Enabled,
                                    SortOrder = c.SortOrder
                                })
                                .ToList(),
                            PublishedChannelId = ticketState.PublishedChannelId,
                            PublishedMessageId = ticketState.PublishedMessageId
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
                AuthoritativeMessageLogs = authoritativeMsgLogs,
                PendingTicketPanelDirectives = pendingTicketPanelDirectives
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
                "ticket_panel" => "Bot 發布工單面板時回報未知錯誤",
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
                "ticket_panel" => await _backend.AckTicketPanelPublishAtomicAsync(
                    ack.GuildId,
                    ack.Version,
                    ack.Success,
                    ack.ChannelId,
                    ack.MessageId,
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
                    "ticket_panel" => $"[工單中心] {reason}",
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

    public async Task<SaveTicketSettingsRequest?> GetSavedTicketSettingsAsRequestAsync(
        string guildId,
        CancellationToken ct = default)
    {
        await _mutex.WaitAsync(ct);
        try
        {
            var existing = await _backend.GetTicketSettingsStateAsync(guildId, ct);
            if (existing is null)
            {
                return null;
            }

            return new SaveTicketSettingsRequest
            {
                PanelLocale = existing.PanelLocale,
                PanelTitle = existing.PanelTitle,
                PanelDescription = existing.PanelDescription,
                PanelChannelId = existing.PanelChannelId,
                OpenCategoryId = existing.OpenCategoryId,
                ArchiveCategoryId = existing.ArchiveCategoryId,
                SupportRoleIds = [..existing.SupportRoleIds],
                Categories = existing.Categories
                    .Select(c => new TicketCategoryDto
                    {
                        CategoryId = c.CategoryId,
                        Name = c.Name,
                        Description = c.Description,
                        Enabled = c.Enabled,
                        SortOrder = c.SortOrder
                    })
                    .ToList()
            };
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task<GuildTicketCenterViewDto> GetGuildTicketCenterViewAsync(
        string guildId,
        string fallbackGuildName,
        string? filterStatus = null,
        string? filterCategoryId = null,
        long? ticketIdFilter = null,
        GuildTicketResourcesSnapshot? liveResourcesOverride = null,
        CancellationToken ct = default)
    {
        await _mutex.WaitAsync(ct);
        try
        {
            if (ticketIdFilter.HasValue)
            {
                if (ticketIdFilter.Value <= 0)
                {
                    throw new TicketLookupValidationException(StatusCodes.Status400BadRequest, "無效的工單 ID 格式。");
                }

                var targetTicket = await _backend.GetTicketByIdAsync(ticketIdFilter.Value, ct);
                if (targetTicket is null)
                {
                    throw new TicketLookupValidationException(StatusCodes.Status404NotFound, "找不到指定的工單。");
                }

                if (!string.Equals(targetTicket.GuildId, guildId, StringComparison.Ordinal))
                {
                    throw new TicketLookupValidationException(
                        StatusCodes.Status403Forbidden,
                        "指定的工單不屬於此伺服器，拒絕跨伺服器存取。");
                }
            }

            var now = _timeProvider.GetUtcNow();
            var metadata = await SafeReadMetadataAsync(ct);
            metadata.Guilds.TryGetValue(guildId, out var guildSnapshot);
            var botStatus = ResolveBotConnectionStatus(metadata, now);
            var settingsState = await _backend.GetTicketSettingsStateAsync(guildId, ct);
            var tickets = await _backend.GetGuildTicketsAsync(guildId, ct);

            return MapGuildTicketCenterView(
                guildSnapshot,
                settingsState,
                tickets,
                guildId,
                fallbackGuildName,
                botStatus,
                filterStatus,
                filterCategoryId,
                ticketIdFilter,
                liveResourcesOverride);
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task<GuildTicketCenterViewDto> SaveTicketSettingsAsync(
        string guildId,
        string fallbackGuildName,
        SaveTicketSettingsRequest request,
        string userId,
        GuildTicketResourcesSnapshot? liveResourcesOverride = null,
        CancellationToken ct = default)
    {
        await _mutex.WaitAsync(ct);
        try
        {
            var now = _timeProvider.GetUtcNow();
            var settingsState = await _backend.SaveTicketSettingsAtomicAsync(
                guildId,
                request,
                userId,
                now,
                ct);
            var tickets = await _backend.GetGuildTicketsAsync(guildId, ct);
            var metadata = await SafeReadMetadataAsync(ct);
            metadata.Guilds.TryGetValue(guildId, out var guildSnapshot);
            var botStatus = ResolveBotConnectionStatus(metadata, now);

            return MapGuildTicketCenterView(
                guildSnapshot,
                settingsState,
                tickets,
                guildId,
                fallbackGuildName,
                botStatus,
                filterStatus: "active",
                filterCategoryId: string.Empty,
                ticketIdFilter: null,
                liveResourcesOverride);
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task<GuildTicketCenterViewDto> RequestTicketPanelPublishAsync(
        string guildId,
        string fallbackGuildName,
        string userId,
        GuildTicketResourcesSnapshot? liveResourcesOverride = null,
        CancellationToken ct = default)
    {
        await _mutex.WaitAsync(ct);
        try
        {
            var now = _timeProvider.GetUtcNow();
            var settingsState = await _backend.RequestTicketPanelPublishAtomicAsync(
                guildId,
                userId,
                now,
                ct);
            var tickets = await _backend.GetGuildTicketsAsync(guildId, ct);
            var metadata = await SafeReadMetadataAsync(ct);
            metadata.Guilds.TryGetValue(guildId, out var guildSnapshot);
            var botStatus = ResolveBotConnectionStatus(metadata, now);

            return MapGuildTicketCenterView(
                guildSnapshot,
                settingsState,
                tickets,
                guildId,
                fallbackGuildName,
                botStatus,
                filterStatus: "active",
                filterCategoryId: string.Empty,
                ticketIdFilter: null,
                liveResourcesOverride);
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

    private async Task<Dictionary<string, GuildTicketSettingsState>?> TryGetAllTicketSettingsStatesForSyncAsync(CancellationToken ct)
    {
        try
        {
            return await _backend.GetAllTicketSettingsStatesAsync(ct);
        }
        catch (SupabaseUpstreamException ex) when (ex.UpstreamStatusCode == 404)
        {
            _logger.LogWarning(
                "Ticket settings table not yet available during bot sync (UpstreamStatus=404, UpstreamCode={Code}). Continuing sync without ticket directives.",
                ex.UpstreamErrorCode ?? "-");
            return null;
        }
    }

    private async Task TrySyncTicketChannelPresenceForSyncAsync(
        string guildId,
        IReadOnlyList<string> liveChannelIds,
        DateTimeOffset nowUtc,
        CancellationToken ct)
    {
        try
        {
            await _backend.SyncTicketChannelPresenceAtomicAsync(guildId, liveChannelIds, nowUtc, ct);
        }
        catch (SupabaseUpstreamException ex) when (ex.UpstreamStatusCode == 404)
        {
            // Ignore 404 before migration 005_ticket_center_mvp.sql is applied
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

    private static GuildTicketCenterViewDto MapGuildTicketCenterView(
        BotGuildSnapshot? guildSnapshot,
        GuildTicketSettingsState? settingsState,
        IReadOnlyList<GuildTicketRecord> allTickets,
        string guildId,
        string fallbackGuildName,
        string botConnectionStatus,
        string? filterStatus,
        string? filterCategoryId,
        long? ticketIdFilter,
        GuildTicketResourcesSnapshot? liveResourcesOverride)
    {
        var sourceChannels = liveResourcesOverride?.Channels ?? (IReadOnlyList<GuildChannelInfo>?)guildSnapshot?.Channels ?? [];
        var sourceCategories = liveResourcesOverride?.Categories ?? (IReadOnlyList<GuildCategoryInfo>?)guildSnapshot?.Categories ?? [];
        var sourceRoles = liveResourcesOverride?.Roles ?? (IReadOnlyList<GuildRoleInfo>?)guildSnapshot?.Roles ?? [];
        var botPerms = liveResourcesOverride?.BotPermissions ?? guildSnapshot?.BotPermissions;

        var channelLookup = sourceChannels.ToDictionary(c => c.Id, c => c, StringComparer.Ordinal);
        var categoryLookup = sourceCategories.ToDictionary(c => c.Id, c => c, StringComparer.Ordinal);
        var roleLookup = sourceRoles.ToDictionary(r => r.Id, r => r.Name, StringComparer.Ordinal);

        HashSet<string>? liveChannelSet = null;
        if (guildSnapshot?.LiveChannelIds is { Count: > 0 } rawLive)
        {
            liveChannelSet = new HashSet<string>(rawLive, StringComparer.Ordinal);
        }

        var sendableChannels = sourceChannels
            .Where(c => c.CanSendWelcomeMessage)
            .Select(c => new GuildChannelOptionDto { Id = c.Id, Name = c.Name })
            .ToList();

        var discordCategories = sourceCategories
            .Select(c => new GuildCategoryOptionDto
            {
                Id = c.Id,
                Name = c.Name,
                CanManageCategory = c.CanManageCategory
            })
            .ToList();

        var guildRoles = sourceRoles
            .Select(r => new GuildRoleOptionDto { Id = r.Id, Name = r.Name })
            .ToList();

        var readinessIssues = new List<string>();
        var canManageCh = botPerms?.CanManageChannels ?? true;
        var canManageRoles = botPerms?.CanManageRoles ?? true;
        var canSendPanel = true;

        if (botPerms is not null)
        {
            if (!botPerms.CanManageChannels)
            {
                readinessIssues.Add("Bot 缺少「管理頻道（Manage Channels）」權限，無法建立或封存私人工單頻道。");
            }

            if (!botPerms.CanManageRoles)
            {
                readinessIssues.Add("Bot 缺少「管理身分組／權限（Manage Roles）」權限，無法設定私人工單頻道權限覆寫。");
            }
        }

        if (settingsState is not null && !string.IsNullOrWhiteSpace(settingsState.PanelChannelId))
        {
            if (!channelLookup.TryGetValue(settingsState.PanelChannelId, out var pCh))
            {
                canSendPanel = false;
                readinessIssues.Add($"已設定的面板頻道（{settingsState.PanelChannelId}）不存在或非文字頻道。");
            }
            else if (!pCh.CanSendWelcomeMessage)
            {
                canSendPanel = false;
                readinessIssues.Add($"Bot 在面板頻道 #{pCh.Name} 缺少檢視、發送訊息或嵌入連結權限。");
            }
        }

        var readiness = new TicketBotReadinessDto
        {
            Ready = readinessIssues.Count == 0,
            CanManageChannels = canManageCh,
            CanManageRoles = canManageRoles,
            CanSendPanelMessage = canSendPanel,
            Issues = readinessIssues,
            FixGuidance = readinessIssues.Count == 0
                ? string.Empty
                : "請至 Discord「伺服器設定 → 身分組」為 SuDo 開啟「管理頻道」與「管理身分組／權限」，並確認面板頻道與工單／封存分類允許 Bot 檢視、發送訊息與管理頻道。"
        };

        var settingsDto = new TicketSettingsViewDto();
        if (settingsState is null)
        {
            settingsDto.IsConfigured = false;
            settingsDto.PublishStatus = "Unconfigured";
            settingsDto.PublishStatusText = "尚未設定";
        }
        else
        {
            channelLookup.TryGetValue(settingsState.PanelChannelId, out var panelChInfo);
            categoryLookup.TryGetValue(settingsState.OpenCategoryId, out var openCatInfo);
            categoryLookup.TryGetValue(settingsState.ArchiveCategoryId, out var archiveCatInfo);
            channelLookup.TryGetValue(settingsState.PublishedChannelId, out var pubChInfo);

            var pubStatusRaw = settingsState.PublishStatus?.Trim() ?? string.Empty;
            string pubStatus;
            string pubStatusText;
            if (string.Equals(pubStatusRaw, "Pending", StringComparison.OrdinalIgnoreCase))
            {
                pubStatus = "Pending";
                pubStatusText = "待處理";
            }
            else if (string.Equals(pubStatusRaw, "Failed", StringComparison.OrdinalIgnoreCase))
            {
                pubStatus = "Failed";
                pubStatusText = "發布失敗";
            }
            else if (string.Equals(pubStatusRaw, "Published", StringComparison.OrdinalIgnoreCase) ||
                     !string.IsNullOrWhiteSpace(settingsState.PublishedMessageId))
            {
                pubStatus = "Published";
                pubStatusText = "已發布";
            }
            else
            {
                pubStatus = "Unpublished";
                pubStatusText = "尚未發布";
            }

            var pubChExists = !string.IsNullOrWhiteSpace(settingsState.PublishedChannelId) &&
                              (liveChannelSet is null || liveChannelSet.Contains(settingsState.PublishedChannelId));
            var pubUrl = pubChExists && !string.IsNullOrWhiteSpace(settingsState.PublishedMessageId)
                ? $"https://discord.com/channels/{guildId}/{settingsState.PublishedChannelId}/{settingsState.PublishedMessageId}"
                : string.Empty;

            settingsDto = new TicketSettingsViewDto
            {
                IsConfigured = true,
                SettingsVersion = settingsState.SettingsVersion,
                UpdatedAtDisplay = FormatTimestamp(settingsState.SettingsUpdatedAtUtc),
                PanelLocale = settingsState.PanelLocale,
                PanelTitle = settingsState.PanelTitle,
                PanelDescription = settingsState.PanelDescription,
                PanelChannelId = settingsState.PanelChannelId,
                PanelChannelName = panelChInfo?.Name ?? string.Empty,
                OpenCategoryId = settingsState.OpenCategoryId,
                OpenCategoryName = openCatInfo?.Name ?? string.Empty,
                ArchiveCategoryId = settingsState.ArchiveCategoryId,
                ArchiveCategoryName = archiveCatInfo?.Name ?? string.Empty,
                SupportRoleIds = [..settingsState.SupportRoleIds],
                SupportRoles = settingsState.SupportRoleIds
                    .Select(rid => new GuildRoleOptionDto
                    {
                        Id = rid,
                        Name = roleLookup.TryGetValue(rid, out var rName) ? rName : rid
                    })
                    .ToList(),
                Categories = settingsState.Categories
                    .OrderBy(c => c.SortOrder)
                    .Select(c => new TicketCategoryDto
                    {
                        CategoryId = c.CategoryId,
                        Name = c.Name,
                        Description = c.Description,
                        Enabled = c.Enabled,
                        SortOrder = c.SortOrder
                    })
                    .ToList(),
                PublishStatus = pubStatus,
                PublishStatusText = pubStatusText,
                PublishVersion = settingsState.PublishVersion,
                PublishFailureReason = settingsState.PublishFailureReason,
                PublishUpdatedAtDisplay = settingsState.PublishUpdatedAtUtc.HasValue
                    ? FormatTimestamp(settingsState.PublishUpdatedAtUtc.Value)
                    : string.Empty,
                PublishedChannelId = settingsState.PublishedChannelId,
                PublishedChannelName = pubChInfo?.Name ?? string.Empty,
                PublishedMessageId = settingsState.PublishedMessageId,
                PublishedPanelUrl = pubUrl,
                PublishedAtDisplay = settingsState.PublishedAtUtc.HasValue
                    ? FormatTimestamp(settingsState.PublishedAtUtc.Value)
                    : string.Empty
            };
        }

        var counts = new TicketQueueSummaryCountsDto();
        foreach (var t in allTickets)
        {
            if (string.Equals(t.Status, "CreateFailed", StringComparison.OrdinalIgnoreCase))
            {
                counts.TotalCount++;
                continue;
            }

            counts.TotalCount++;
            switch (t.Status)
            {
                case "Creating":
                case "Open":
                    counts.OpenCount++;
                    counts.ActiveCount++;
                    break;
                case "Claimed":
                    counts.ClaimedCount++;
                    counts.ActiveCount++;
                    break;
                case "Archiving":
                case "ArchiveFailed":
                    counts.ArchiveFailedCount++;
                    counts.ActiveCount++;
                    break;
                case "Closed":
                    counts.ClosedCount++;
                    break;
            }
        }

        var normalizedStatusFilter = (filterStatus ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "open" => "open",
            "claimed" => "claimed",
            "failed" => "failed",
            "closed" => "closed",
            "all" => "all",
            _ => "active"
        };
        var normalizedCategoryFilter = filterCategoryId?.Trim() ?? string.Empty;

        var categoryNameLookup = (settingsState?.Categories ?? [])
            .ToDictionary(c => c.CategoryId, c => c.Name, StringComparer.Ordinal);

        var filteredItems = new List<TicketQueueItemDto>();
        foreach (var t in allTickets.OrderByDescending(x => x.TicketNumber))
        {
            if (ticketIdFilter.HasValue && t.Id != ticketIdFilter.Value)
            {
                continue;
            }

            if (string.Equals(t.Status, "CreateFailed", StringComparison.OrdinalIgnoreCase) &&
                normalizedStatusFilter is not ("failed" or "all"))
            {
                continue;
            }

            var statusMatches = normalizedStatusFilter switch
            {
                "active" => t.Status is "Creating" or "Open" or "Claimed" or "Archiving" or "ArchiveFailed",
                "open" => t.Status is "Creating" or "Open",
                "claimed" => t.Status == "Claimed",
                "failed" => t.Status is "ArchiveFailed" or "CreateFailed",
                "closed" => t.Status == "Closed",
                "all" => true,
                _ => t.Status is "Creating" or "Open" or "Claimed" or "Archiving" or "ArchiveFailed"
            };
            if (!statusMatches)
            {
                continue;
            }

            if (normalizedCategoryFilter.Length > 0 &&
                !string.Equals(t.CategoryId, normalizedCategoryFilter, StringComparison.Ordinal))
            {
                continue;
            }

            var resolvedCatName = !string.IsNullOrWhiteSpace(t.CategoryName)
                ? t.CategoryName
                : (categoryNameLookup.TryGetValue(t.CategoryId, out var cfgCatName) ? cfgCatName : t.CategoryId);

            var chExists = t.ChannelExists &&
                           !string.IsNullOrWhiteSpace(t.ChannelId) &&
                           (liveChannelSet is null || liveChannelSet.Contains(t.ChannelId));

            var claimedDisplay = !string.IsNullOrWhiteSpace(t.ClaimedByDisplayName)
                ? (!string.IsNullOrWhiteSpace(t.ClaimedByUserId)
                    ? $"{t.ClaimedByDisplayName} ({t.ClaimedByUserId})"
                    : t.ClaimedByDisplayName!)
                : (!string.IsNullOrWhiteSpace(t.ClaimedByUserId) ? t.ClaimedByUserId! : "尚未指派");

            var statusText = t.Status switch
            {
                "Creating" => "建立中",
                "Open" => "待接單",
                "Claimed" => "處理中",
                "Archiving" => "封存中",
                "ArchiveFailed" => "封存失敗（待重試）",
                "CreateFailed" => "建立失敗",
                "Closed" => "已結案",
                _ => t.Status
            };

            filteredItems.Add(new TicketQueueItemDto
            {
                TicketId = t.Id,
                GuildId = t.GuildId,
                TicketNumber = t.TicketNumber,
                TicketNumberDisplay = $"#{t.TicketNumber:D4}",
                CategoryId = t.CategoryId,
                CategoryName = resolvedCatName,
                Status = t.Status,
                StatusText = statusText,
                CreatedAtDisplay = FormatTimestamp(t.CreatedAtUtc),
                ClaimedByUserId = t.ClaimedByUserId,
                ClaimedByDisplay = claimedDisplay,
                ChannelId = t.ChannelId,
                ChannelExists = chExists,
                DiscordChannelUrl = chExists ? $"https://discord.com/channels/{guildId}/{t.ChannelId}" : string.Empty,
                LastError = t.LastError
            });
        }

        return new GuildTicketCenterViewDto
        {
            GuildId = guildId,
            GuildName = guildSnapshot?.Name ?? fallbackGuildName,
            BotConnectionStatus = botConnectionStatus,
            SendableChannels = sendableChannels,
            DiscordCategories = discordCategories,
            GuildRoles = guildRoles,
            BotReadiness = readiness,
            Settings = settingsDto,
            FilterStatus = normalizedStatusFilter,
            FilterCategoryId = normalizedCategoryFilter,
            QueueCounts = counts,
            Tickets = filteredItems
        };
    }
}
