using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using SuDoBot.Web.Configuration;
using SuDoBot.Web.Models;

namespace SuDoBot.Web.Services;

public sealed class PortalStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private static readonly TimeSpan TaipeiOffset = TimeSpan.FromHours(8);

    private readonly SemaphoreSlim _mutex = new(1, 1);
    private readonly string _stateFilePath;
    private readonly PortalRuntimeOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<PortalStateStore> _logger;

    public PortalStateStore(
        IOptions<PortalRuntimeOptions> options,
        IWebHostEnvironment env,
        TimeProvider timeProvider,
        ILogger<PortalStateStore> logger)
    {
        _options = options.Value;
        _timeProvider = timeProvider;
        _logger = logger;

        _stateFilePath = Path.IsPathRooted(_options.StateFilePath)
            ? _options.StateFilePath
            : Path.GetFullPath(Path.Combine(env.ContentRootPath, _options.StateFilePath));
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
            var state = await LoadStateOrCreateUnlockedAsync(ct);
            var now = _timeProvider.GetUtcNow();

            state.LastHeartbeatUtc = now;
            state.BotIsConnected = request.IsConnected;
            if (!string.IsNullOrWhiteSpace(request.BotTag))
            {
                state.BotTag = request.BotTag.Trim();
            }

            var updatedGuilds = new Dictionary<string, BotGuildSnapshot>(StringComparer.Ordinal);
            foreach (var guild in request.Guilds)
            {
                if (string.IsNullOrWhiteSpace(guild.Id))
                {
                    continue;
                }

                updatedGuilds[guild.Id] = guild;
                ReconcileGuildSeed(state, guild, now);
            }

            state.Guilds = updatedGuilds;

            var directives = new List<PendingWelcomeDirective>();
            foreach (var (guildId, welcomeState) in state.WelcomeStates)
            {
                if (!state.Guilds.ContainsKey(guildId))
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
            }

            await SaveStateAtomicUnlockedAsync(state, ct);

            return new BotSyncResponse
            {
                ServerTimeUtc = now,
                PendingDirectives = directives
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
            var state = await LoadStateOrCreateUnlockedAsync(ct);
            var now = _timeProvider.GetUtcNow();

            if (!state.WelcomeStates.TryGetValue(ack.GuildId, out var welcomeState) ||
                welcomeState.LatestAttempt is null ||
                welcomeState.LatestAttempt.Version != ack.Version)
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
                var guildName = state.Guilds.TryGetValue(ack.GuildId, out var g) ? g.Name : ack.GuildId;
                AppendFailureUnlocked(state, new ApplyFailureEntry
                {
                    TimestampUtc = now,
                    GuildId = ack.GuildId,
                    GuildName = guildName,
                    Version = ack.Version,
                    Reason = reason
                });
            }

            await SaveStateAtomicUnlockedAsync(state, ct);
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
            var state = await LoadStateOrCreateUnlockedAsync(ct);
            var now = _timeProvider.GetUtcNow();

            if (!state.WelcomeStates.TryGetValue(guildId, out var welcomeState))
            {
                welcomeState = new GuildWelcomeState
                {
                    GuildId = guildId,
                    NextVersion = 1
                };
                state.WelcomeStates[guildId] = welcomeState;
            }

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

            await SaveStateAtomicUnlockedAsync(state, ct);
            return MapGuildWelcomeView(state, guildId, fallbackGuildName);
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
            var state = await LoadStateOrCreateUnlockedAsync(ct);
            var now = _timeProvider.GetUtcNow();
            var guildName = state.Guilds.TryGetValue(guildId, out var g) && !string.IsNullOrWhiteSpace(g.Name)
                ? g.Name
                : fallbackGuildName;

            AppendFailureUnlocked(state, new ApplyFailureEntry
            {
                TimestampUtc = now,
                GuildId = guildId,
                GuildName = string.IsNullOrWhiteSpace(guildName) ? guildId : guildName,
                Version = null,
                Reason = reason
            });

            await SaveStateAtomicUnlockedAsync(state, ct);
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
            var state = await LoadStateOrCreateUnlockedAsync(ct);
            return MapGuildWelcomeView(state, guildId, fallbackGuildName, liveChannelsOverride);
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
            var state = await LoadStateOrCreateUnlockedAsync(ct);
            return state.Guilds.Values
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
            var state = await LoadStateOrCreateUnlockedAsync(ct);
            return state.Guilds.TryGetValue(guildId, out var guild) ? guild : null;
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
            PortalPersistentState state;
            try
            {
                state = await LoadStateStrictUnlockedAsync(ct);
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

            if (state.LastHeartbeatUtc is null)
            {
                connectionStatus = "未知";
                heartbeatDisplay = "尚未回報";
            }
            else
            {
                heartbeatDisplay = FormatTimestamp(state.LastHeartbeatUtc.Value);
                var timeout = TimeSpan.FromSeconds(Math.Max(5, _options.HeartbeatTimeoutSeconds));
                var elapsed = now - state.LastHeartbeatUtc.Value;

                if (elapsed > timeout || state.BotIsConnected is null)
                {
                    connectionStatus = "未知";
                }
                else if (state.BotIsConnected.Value)
                {
                    connectionStatus = "已連線";
                }
                else
                {
                    connectionStatus = "離線";
                }
            }

            var guilds = state.Guilds.Values
                .OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
                .Select(g => new OwnerGuildItemDto
                {
                    Id = g.Id,
                    Name = g.Name,
                    MemberCount = g.MemberCount
                })
                .ToList();

            var failures = state.RecentFailures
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
                LastHeartbeatUtc = state.LastHeartbeatUtc,
                BotTag = state.BotTag,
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

    private static void ReconcileGuildSeed(PortalPersistentState state, BotGuildSnapshot guild, DateTimeOffset now)
    {
        if (guild.ActiveWelcome is null)
        {
            return;
        }

        var seed = guild.ActiveWelcome;
        var hasSeedData = seed.Enabled || !string.IsNullOrWhiteSpace(seed.ChannelId) || seed.AppliedVersion.HasValue;

        if (!state.WelcomeStates.TryGetValue(guild.Id, out var existing))
        {
            if (!hasSeedData)
            {
                return;
            }

            var initialVersion = Math.Max(1L, seed.AppliedVersion ?? 1L);
            var msg = string.IsNullOrWhiteSpace(seed.WelcomeMessage) ? "Welcome {user}!" : seed.WelcomeMessage;
            var record = new GuildWelcomeState
            {
                GuildId = guild.Id,
                NextVersion = initialVersion + 1,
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
            state.WelcomeStates[guild.Id] = record;
            return;
        }

        // Do not overwrite Pending or Failed attempts during background sync!
        if (existing.LatestAttempt is { Status: ApplyStatus.Pending or ApplyStatus.Failed })
        {
            return;
        }

        // If Bot reports an external update (e.g. via /set_join_ch slash command) while portal state is idle/Applied
        var currentApplied = existing.AppliedConfig;
        var incomingMsg = string.IsNullOrWhiteSpace(seed.WelcomeMessage) ? "Welcome {user}!" : seed.WelcomeMessage;
        var incomingChannel = seed.ChannelId ?? string.Empty;

        if (currentApplied is null && hasSeedData)
        {
            var version = existing.NextVersion++;
            existing.AppliedConfig = new WelcomeSettingSnapshot
            {
                Version = version,
                Enabled = seed.Enabled,
                ChannelId = incomingChannel,
                WelcomeMessage = incomingMsg,
                UpdatedAtUtc = now,
                UpdatedByUserId = "bot-sync"
            };
            existing.LatestAttempt = new WelcomeAttemptRecord
            {
                Version = version,
                Enabled = seed.Enabled,
                ChannelId = incomingChannel,
                WelcomeMessage = incomingMsg,
                Status = ApplyStatus.Applied,
                UpdatedAtUtc = now,
                UpdatedByUserId = "bot-sync"
            };
            return;
        }

        if (currentApplied is not null &&
            (currentApplied.Enabled != seed.Enabled ||
             !string.Equals(currentApplied.ChannelId, incomingChannel, StringComparison.Ordinal) ||
             !string.Equals(currentApplied.WelcomeMessage, incomingMsg, StringComparison.Ordinal)))
        {
            var version = existing.NextVersion++;
            existing.AppliedConfig = new WelcomeSettingSnapshot
            {
                Version = version,
                Enabled = seed.Enabled,
                ChannelId = incomingChannel,
                WelcomeMessage = incomingMsg,
                UpdatedAtUtc = now,
                UpdatedByUserId = "bot-sync"
            };
            existing.LatestAttempt = new WelcomeAttemptRecord
            {
                Version = version,
                Enabled = seed.Enabled,
                ChannelId = incomingChannel,
                WelcomeMessage = incomingMsg,
                Status = ApplyStatus.Applied,
                UpdatedAtUtc = now,
                UpdatedByUserId = "bot-sync"
            };
        }
    }

    private void AppendFailureUnlocked(PortalPersistentState state, ApplyFailureEntry entry)
    {
        state.RecentFailures.Add(entry);
        var max = Math.Max(10, _options.MaxFailureRecords);
        if (state.RecentFailures.Count > max)
        {
            state.RecentFailures = state.RecentFailures
                .OrderByDescending(f => f.TimestampUtc)
                .Take(max)
                .ToList();
        }
    }

    private static GuildWelcomeViewDto MapGuildWelcomeView(
        PortalPersistentState state,
        string guildId,
        string fallbackGuildName,
        IReadOnlyList<GuildChannelInfo>? liveChannelsOverride = null)
    {
        state.Guilds.TryGetValue(guildId, out var guildSnapshot);
        state.WelcomeStates.TryGetValue(guildId, out var welcomeState);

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

    private async Task<PortalPersistentState> LoadStateOrCreateUnlockedAsync(CancellationToken ct)
    {
        try
        {
            return await LoadStateStrictUnlockedAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Portal state file could not be read; initializing empty state.");
            return new PortalPersistentState();
        }
    }

    private async Task<PortalPersistentState> LoadStateStrictUnlockedAsync(CancellationToken ct)
    {
        if (!File.Exists(_stateFilePath))
        {
            return new PortalPersistentState();
        }

        var json = await File.ReadAllTextAsync(_stateFilePath, Encoding.UTF8, ct);
        if (string.IsNullOrWhiteSpace(json))
        {
            return new PortalPersistentState();
        }

        var parsed = JsonSerializer.Deserialize<PortalPersistentState>(json, JsonOptions);
        return parsed ?? new PortalPersistentState();
    }

    private async Task SaveStateAtomicUnlockedAsync(PortalPersistentState state, CancellationToken ct)
    {
        var directory = Path.GetDirectoryName(_stateFilePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempFile = $"{_stateFilePath}.{Guid.NewGuid():N}.tmp";
        var json = JsonSerializer.Serialize(state, JsonOptions);
        await File.WriteAllTextAsync(tempFile, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct);
        File.Move(tempFile, _stateFilePath, overwrite: true);
    }
}
