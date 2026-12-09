namespace SuDoBot.Web.Configuration;

public sealed class DiscordOptions
{
    public const string SectionName = "Discord";

    public string ClientId { get; set; } = string.Empty;
    public string ClientSecret { get; set; } = string.Empty;
    public string BotToken { get; set; } = string.Empty;
    public string OwnerId { get; set; } = string.Empty;
    public string ApiBaseUrl { get; set; } = "https://discord.com/api/v10";
}

public sealed class SupabaseOptions
{
    public const string SectionName = "Supabase";

    public string Url { get; set; } = string.Empty;
    public string ServiceRoleKey { get; set; } = string.Empty;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Url) &&
        !string.IsNullOrWhiteSpace(ServiceRoleKey);
}

public sealed class PortalRuntimeOptions
{
    public const string SectionName = "Portal";

    public string SharedSecret { get; set; } = string.Empty;
    public string StateFilePath { get; set; } = "App_Data/portal-state.json";
    public int HeartbeatTimeoutSeconds { get; set; } = 30;
    public int MaxFailureRecords { get; set; } = 100;
}

public static class DotEnvConfigurationLoader
{
    private static readonly (string EnvName, string ConfigKey)[] EnvKeyMappings =
    [
        ("DISCORD_CLIENT_ID", "Discord:ClientId"),
        ("DISCORD_CLIENT_SECRET", "Discord:ClientSecret"),
        ("BOT_TOKEN", "Discord:BotToken"),
        ("DISCORD_BOT_TOKEN", "Discord:BotToken"),
        ("OWNER_ID", "Discord:OwnerId"),
        ("DISCORD_OWNER_ID", "Discord:OwnerId"),
        ("SUPABASE_URL", "Supabase:Url"),
        ("SUPABASE_SERVICE_ROLE_KEY", "Supabase:ServiceRoleKey"),
        ("SUPABASE_SECRET_KEY", "Supabase:ServiceRoleKey"),
        ("PORTAL_SHARED_SECRET", "Portal:SharedSecret"),
        ("PORTAL_STATE_FILE", "Portal:StateFilePath"),
        ("PORTAL_HEARTBEAT_TIMEOUT_SECONDS", "Portal:HeartbeatTimeoutSeconds"),
    ];

    private static readonly Dictionary<string, string> EnvKeyMap = EnvKeyMappings
        .ToDictionary(x => x.EnvName, x => x.ConfigKey, StringComparer.OrdinalIgnoreCase);

    public static string StripWrappingQuotes(string raw)
    {
        var val = raw.Trim();
        if (val.Length >= 2 &&
            ((val.StartsWith('"') && val.EndsWith('"')) || (val.StartsWith('\'') && val.EndsWith('\''))))
        {
            return val[1..^1].Trim();
        }

        return val;
    }

    public static IDictionary<string, string?> LoadFallbackValues(string contentRootPath)
    {
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        // First read from process environment variables in priority order if present
        foreach (var (envName, configKey) in EnvKeyMappings)
        {
            if (result.ContainsKey(configKey))
            {
                continue;
            }

            var envVal = Environment.GetEnvironmentVariable(envName);
            if (!string.IsNullOrWhiteSpace(envVal))
            {
                var cleaned = StripWrappingQuotes(envVal);
                if (!string.IsNullOrWhiteSpace(cleaned))
                {
                    result[configKey] = cleaned;
                }
            }
        }

        // Next check .env in contentRootPath or up to 2 parent levels (e.g. repo root when running from web/SuDoBot.Web)
        var dir = new DirectoryInfo(contentRootPath);
        for (var depth = 0; depth <= 2 && dir is not null; depth++, dir = dir.Parent)
        {
            var envFilePath = Path.Combine(dir.FullName, ".env");
            if (!File.Exists(envFilePath))
            {
                continue;
            }

            foreach (var rawLine in File.ReadAllLines(envFilePath))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith('#'))
                {
                    continue;
                }

                var eqIndex = line.IndexOf('=');
                if (eqIndex <= 0)
                {
                    continue;
                }

                var key = line[..eqIndex].Trim();
                var val = StripWrappingQuotes(line[(eqIndex + 1)..]);

                if (EnvKeyMap.TryGetValue(key, out var mappedKey) &&
                    !result.ContainsKey(mappedKey) &&
                    !string.IsNullOrWhiteSpace(val))
                {
                    result[mappedKey] = val;
                }
            }

            break;
        }

        return result;
    }
}
