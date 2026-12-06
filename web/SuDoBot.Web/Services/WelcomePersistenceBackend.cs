using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using SuDoBot.Web.Configuration;
using SuDoBot.Web.Models;

namespace SuDoBot.Web.Services;

public interface IWelcomePersistenceBackend
{
    string BackendKind { get; }

    Task<PortalRuntimeMetadata> ReadRuntimeMetadataAsync(CancellationToken ct = default);

    Task WriteRuntimeMetadataAsync(PortalRuntimeMetadata metadata, CancellationToken ct = default);

    Task<Dictionary<string, GuildWelcomeState>> GetAllGuildStatesAsync(CancellationToken ct = default);

    Task<GuildWelcomeState?> GetGuildStateAsync(string guildId, CancellationToken ct = default);

    Task UpsertGuildStateAsync(GuildWelcomeState state, CancellationToken ct = default);

    Task AppendFailureAsync(ApplyFailureEntry entry, int maxRecords, CancellationToken ct = default);

    Task<IReadOnlyList<ApplyFailureEntry>> GetRecentFailuresAsync(int limit, CancellationToken ct = default);
}

public sealed class PortalRuntimeMetadata
{
    public DateTimeOffset? LastHeartbeatUtc { get; set; }
    public bool? BotIsConnected { get; set; }
    public string? BotTag { get; set; }
    public Dictionary<string, BotGuildSnapshot> Guilds { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// Supabase PostgreSQL persistence via PostgREST (/rest/v1/) using server-side SUPABASE_SERVICE_ROLE_KEY.
/// Stores welcome_guild_settings and welcome_apply_failures durably in PostgreSQL while keeping
/// rapid 5s Bot heartbeat/channel snapshots in server memory.
/// </summary>
public sealed class SupabaseWelcomePersistenceBackend : IWelcomePersistenceBackend
{
    private static readonly JsonSerializerOptions SnakeCaseJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly SupabaseOptions _options;
    private readonly TimeProvider _timeProvider;
    private PortalRuntimeMetadata _runtimeMetadata = new();

    public SupabaseWelcomePersistenceBackend(
        IHttpClientFactory httpClientFactory,
        IOptions<SupabaseOptions> options,
        TimeProvider timeProvider)
    {
        _httpClientFactory = httpClientFactory;
        _options = options.Value;
        _timeProvider = timeProvider;
    }

    public string BackendKind => "Supabase";

    public Task<PortalRuntimeMetadata> ReadRuntimeMetadataAsync(CancellationToken ct = default)
    {
        return Task.FromResult(_runtimeMetadata);
    }

    public Task WriteRuntimeMetadataAsync(PortalRuntimeMetadata metadata, CancellationToken ct = default)
    {
        _runtimeMetadata = metadata;
        return Task.CompletedTask;
    }

    public async Task<Dictionary<string, GuildWelcomeState>> GetAllGuildStatesAsync(CancellationToken ct = default)
    {
        using var req = CreateRequest(HttpMethod.Get, "/rest/v1/welcome_guild_settings?select=*");
        using var resp = await SendRequiredAsync(req, ct);
        var rows = await JsonSerializer.DeserializeAsync<List<SupabaseWelcomeRow>>(
            await resp.Content.ReadAsStreamAsync(ct),
            SnakeCaseJsonOptions,
            ct) ?? [];

        var map = new Dictionary<string, GuildWelcomeState>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (string.IsNullOrWhiteSpace(row.GuildId))
            {
                continue;
            }
            map[row.GuildId] = MapRowToDomain(row);
        }

        return map;
    }

    public async Task<GuildWelcomeState?> GetGuildStateAsync(string guildId, CancellationToken ct = default)
    {
        var encodedId = Uri.EscapeDataString(guildId);
        using var req = CreateRequest(HttpMethod.Get, $"/rest/v1/welcome_guild_settings?guild_id=eq.{encodedId}&select=*&limit=1");
        using var resp = await SendRequiredAsync(req, ct);
        var rows = await JsonSerializer.DeserializeAsync<List<SupabaseWelcomeRow>>(
            await resp.Content.ReadAsStreamAsync(ct),
            SnakeCaseJsonOptions,
            ct);

        var first = rows?.FirstOrDefault();
        return first is null ? null : MapRowToDomain(first);
    }

    public async Task UpsertGuildStateAsync(GuildWelcomeState state, CancellationToken ct = default)
    {
        var row = MapDomainToRow(state, _timeProvider.GetUtcNow());
        var payload = JsonSerializer.Serialize(row, SnakeCaseJsonOptions);

        using var req = CreateRequest(HttpMethod.Post, "/rest/v1/welcome_guild_settings?on_conflict=guild_id");
        req.Headers.TryAddWithoutValidation("Prefer", "resolution=merge-duplicates,return=minimal");
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

        using var _ = await SendRequiredAsync(req, ct);
    }

    public async Task AppendFailureAsync(ApplyFailureEntry entry, int maxRecords, CancellationToken ct = default)
    {
        var row = new SupabaseFailureInsertRow
        {
            OccurredAt = entry.TimestampUtc,
            GuildId = entry.GuildId,
            GuildName = entry.GuildName,
            Version = entry.Version,
            Reason = entry.Reason
        };
        var payload = JsonSerializer.Serialize(row, SnakeCaseJsonOptions);

        using var req = CreateRequest(HttpMethod.Post, "/rest/v1/welcome_apply_failures");
        req.Headers.TryAddWithoutValidation("Prefer", "return=minimal");
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");

        using var _ = await SendRequiredAsync(req, ct);
    }

    public async Task<IReadOnlyList<ApplyFailureEntry>> GetRecentFailuresAsync(int limit, CancellationToken ct = default)
    {
        var effectiveLimit = Math.Clamp(limit, 1, 500);
        using var req = CreateRequest(
            HttpMethod.Get,
            $"/rest/v1/welcome_apply_failures?select=occurred_at,guild_id,guild_name,version,reason&order=occurred_at.desc,id.desc&limit={effectiveLimit}");
        using var resp = await SendRequiredAsync(req, ct);

        var rows = await JsonSerializer.DeserializeAsync<List<SupabaseFailureInsertRow>>(
            await resp.Content.ReadAsStreamAsync(ct),
            SnakeCaseJsonOptions,
            ct) ?? [];

        return rows.Select(r => new ApplyFailureEntry
        {
            TimestampUtc = r.OccurredAt,
            GuildId = r.GuildId,
            GuildName = r.GuildName,
            Version = r.Version,
            Reason = r.Reason
        }).ToList();
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string relativePathAndQuery)
    {
        var baseUrl = _options.Url.Trim().TrimEnd('/');
        var key = _options.ServiceRoleKey.Trim();
        var req = new HttpRequestMessage(method, $"{baseUrl}{relativePathAndQuery}");
        req.Headers.TryAddWithoutValidation("apikey", key);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return req;
    }

    private async Task<HttpResponseMessage> SendRequiredAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var client = _httpClientFactory.CreateClient("SupabaseRest");
        var resp = await client.SendAsync(request, ct);
        if (!resp.IsSuccessStatusCode)
        {
            resp.Dispose();
            throw new HttpRequestException($"Supabase REST request failed with HTTP {(int)resp.StatusCode} for {request.Method} {request.RequestUri?.AbsolutePath}.");
        }
        return resp;
    }

    private static GuildWelcomeState MapRowToDomain(SupabaseWelcomeRow row)
    {
        WelcomeSettingSnapshot? applied = null;
        if (row.AppliedVersion.HasValue)
        {
            applied = new WelcomeSettingSnapshot
            {
                Version = row.AppliedVersion.Value,
                Enabled = row.AppliedEnabled ?? false,
                ChannelId = row.AppliedChannelId ?? string.Empty,
                WelcomeMessage = string.IsNullOrWhiteSpace(row.AppliedWelcomeMessage)
                    ? "Welcome {user}!"
                    : row.AppliedWelcomeMessage,
                UpdatedAtUtc = row.AppliedUpdatedAt ?? row.UpdatedAt ?? DateTimeOffset.UnixEpoch,
                UpdatedByUserId = row.AppliedUpdatedBy ?? string.Empty
            };
        }

        WelcomeAttemptRecord? attempt = null;
        if (row.LatestVersion.HasValue)
        {
            var status = Enum.TryParse<ApplyStatus>(row.LatestStatus, ignoreCase: true, out var parsed)
                ? parsed
                : ApplyStatus.Applied;
            attempt = new WelcomeAttemptRecord
            {
                Version = row.LatestVersion.Value,
                Enabled = row.LatestEnabled ?? false,
                ChannelId = row.LatestChannelId ?? string.Empty,
                WelcomeMessage = string.IsNullOrWhiteSpace(row.LatestWelcomeMessage)
                    ? "Welcome {user}!"
                    : row.LatestWelcomeMessage,
                Status = status,
                FailureReason = row.LatestFailureReason,
                UpdatedAtUtc = row.LatestUpdatedAt ?? row.UpdatedAt ?? DateTimeOffset.UnixEpoch,
                UpdatedByUserId = row.LatestUpdatedBy ?? string.Empty
            };
        }

        return new GuildWelcomeState
        {
            GuildId = row.GuildId,
            NextVersion = Math.Max(1L, row.NextVersion),
            MemberRemoveChannel = row.MemberRemoveChannel ?? string.Empty,
            AppliedConfig = applied,
            LatestAttempt = attempt
        };
    }

    private static SupabaseWelcomeRow MapDomainToRow(GuildWelcomeState state, DateTimeOffset nowUtc)
    {
        return new SupabaseWelcomeRow
        {
            GuildId = state.GuildId,
            NextVersion = Math.Max(1L, state.NextVersion),
            AppliedVersion = state.AppliedConfig?.Version,
            AppliedEnabled = state.AppliedConfig?.Enabled,
            AppliedChannelId = state.AppliedConfig?.ChannelId,
            AppliedWelcomeMessage = state.AppliedConfig?.WelcomeMessage,
            AppliedUpdatedAt = state.AppliedConfig?.UpdatedAtUtc,
            AppliedUpdatedBy = state.AppliedConfig?.UpdatedByUserId,
            MemberRemoveChannel = state.MemberRemoveChannel ?? string.Empty,
            LatestVersion = state.LatestAttempt?.Version,
            LatestEnabled = state.LatestAttempt?.Enabled,
            LatestChannelId = state.LatestAttempt?.ChannelId,
            LatestWelcomeMessage = state.LatestAttempt?.WelcomeMessage,
            LatestStatus = state.LatestAttempt?.Status.ToString(),
            LatestFailureReason = state.LatestAttempt?.FailureReason,
            LatestUpdatedAt = state.LatestAttempt?.UpdatedAtUtc,
            LatestUpdatedBy = state.LatestAttempt?.UpdatedByUserId,
            UpdatedAt = nowUtc
        };
    }

    private sealed class SupabaseWelcomeRow
    {
        public string GuildId { get; set; } = string.Empty;
        public long NextVersion { get; set; } = 1;
        public long? AppliedVersion { get; set; }
        public bool? AppliedEnabled { get; set; }
        public string? AppliedChannelId { get; set; }
        public string? AppliedWelcomeMessage { get; set; }
        public DateTimeOffset? AppliedUpdatedAt { get; set; }
        public string? AppliedUpdatedBy { get; set; }
        public string? MemberRemoveChannel { get; set; }
        public long? LatestVersion { get; set; }
        public bool? LatestEnabled { get; set; }
        public string? LatestChannelId { get; set; }
        public string? LatestWelcomeMessage { get; set; }
        public string? LatestStatus { get; set; }
        public string? LatestFailureReason { get; set; }
        public DateTimeOffset? LatestUpdatedAt { get; set; }
        public string? LatestUpdatedBy { get; set; }
        public DateTimeOffset? UpdatedAt { get; set; }
    }

    private sealed class SupabaseFailureInsertRow
    {
        public DateTimeOffset OccurredAt { get; set; }
        public string GuildId { get; set; } = string.Empty;
        public string GuildName { get; set; } = string.Empty;
        public long? Version { get; set; }
        public string Reason { get; set; } = string.Empty;
    }
}

/// <summary>
/// Local JSON file persistence fallback used when Supabase credentials are not configured.
/// </summary>
public sealed class FileWelcomePersistenceBackend : IWelcomePersistenceBackend
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _stateFilePath;

    public FileWelcomePersistenceBackend(IOptions<PortalRuntimeOptions> options, IWebHostEnvironment env)
    {
        var raw = options.Value.StateFilePath;
        _stateFilePath = Path.IsPathRooted(raw)
            ? raw
            : Path.GetFullPath(Path.Combine(env.ContentRootPath, raw));
    }

    public string BackendKind => "LocalFile";

    public async Task<PortalRuntimeMetadata> ReadRuntimeMetadataAsync(CancellationToken ct = default)
    {
        var state = await LoadStrictAsync(ct);
        return new PortalRuntimeMetadata
        {
            LastHeartbeatUtc = state.LastHeartbeatUtc,
            BotIsConnected = state.BotIsConnected,
            BotTag = state.BotTag,
            Guilds = state.Guilds
        };
    }

    public async Task WriteRuntimeMetadataAsync(PortalRuntimeMetadata metadata, CancellationToken ct = default)
    {
        var state = await LoadOrCreateAsync(ct);
        state.LastHeartbeatUtc = metadata.LastHeartbeatUtc;
        state.BotIsConnected = metadata.BotIsConnected;
        state.BotTag = metadata.BotTag;
        state.Guilds = metadata.Guilds;
        await SaveAtomicAsync(state, ct);
    }

    public async Task<Dictionary<string, GuildWelcomeState>> GetAllGuildStatesAsync(CancellationToken ct = default)
    {
        var state = await LoadOrCreateAsync(ct);
        return new Dictionary<string, GuildWelcomeState>(state.WelcomeStates, StringComparer.Ordinal);
    }

    public async Task<GuildWelcomeState?> GetGuildStateAsync(string guildId, CancellationToken ct = default)
    {
        var state = await LoadOrCreateAsync(ct);
        return state.WelcomeStates.TryGetValue(guildId, out var found) ? found : null;
    }

    public async Task UpsertGuildStateAsync(GuildWelcomeState guildState, CancellationToken ct = default)
    {
        var state = await LoadOrCreateAsync(ct);
        state.WelcomeStates[guildState.GuildId] = guildState;
        await SaveAtomicAsync(state, ct);
    }

    public async Task AppendFailureAsync(ApplyFailureEntry entry, int maxRecords, CancellationToken ct = default)
    {
        var state = await LoadOrCreateAsync(ct);
        state.RecentFailures.Add(entry);
        var cap = Math.Max(10, maxRecords);
        if (state.RecentFailures.Count > cap)
        {
            state.RecentFailures = state.RecentFailures
                .OrderByDescending(f => f.TimestampUtc)
                .Take(cap)
                .ToList();
        }
        await SaveAtomicAsync(state, ct);
    }

    public async Task<IReadOnlyList<ApplyFailureEntry>> GetRecentFailuresAsync(int limit, CancellationToken ct = default)
    {
        var state = await LoadStrictAsync(ct);
        return state.RecentFailures
            .OrderByDescending(f => f.TimestampUtc)
            .Take(Math.Max(1, limit))
            .ToList();
    }

    private async Task<PortalPersistentState> LoadOrCreateAsync(CancellationToken ct)
    {
        try
        {
            return await LoadStrictAsync(ct);
        }
        catch
        {
            return new PortalPersistentState();
        }
    }

    private async Task<PortalPersistentState> LoadStrictAsync(CancellationToken ct)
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

        return JsonSerializer.Deserialize<PortalPersistentState>(json, JsonOptions)
               ?? new PortalPersistentState();
    }

    private async Task SaveAtomicAsync(PortalPersistentState state, CancellationToken ct)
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
