using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Options;
using SuDoBot.Web.Configuration;
using SuDoBot.Web.Models;

namespace SuDoBot.Web.Services;

public sealed record RoleChoice(string Id, string Name);
public sealed class OnboardingChoices(string actor)
{
    internal string Actor => actor;
    public List<RoleChoice> Roles { get; } = [];
    public List<GuildChannelInfo> Channels { get; set; } = [];
}

public interface IOnboardingChoices
{
    Task<OnboardingChoices> ChoicesAsync(string guildId, string actor, CancellationToken ct);
}

public sealed partial class DiscordApiPermissionService : IOnboardingChoices
{
    public async Task<OnboardingChoices> ChoicesAsync(string guildId, string actor, CancellationToken ct)
    {
        var choices = new OnboardingChoices(actor);
        var channels = await FetchBotSendableChannelsViaApiAsync(guildId, ct, choices)
            ?? throw new HttpRequestException();
        choices.Channels = channels.Where(c => c.CanSendWelcomeMessage).ToList();
        return choices;
    }

    private async Task PopulateRolesAsync(OnboardingChoices choices, string guildId, JsonElement guild,
        HashSet<string> botRoles, ulong permissions, CancellationToken ct)
    {
        if ((permissions & (1UL << 28)) == 0) return;
        var owner = guild.GetProperty("owner_id").GetString() == choices.Actor;
        HashSet<string> actorRoles = [];
        if (!owner)
        {
            using var request = CreateBotRequest(HttpMethod.Get, $"/guilds/{guildId}/members/{choices.Actor}");
            using var response = await SendDiscordAsync(request, ct);
            if (response?.IsSuccessStatusCode != true) throw new HttpRequestException();
            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
            actorRoles = ParseMemberRoleIds(doc.RootElement);
        }

        var roles = guild.GetProperty("roles").EnumerateArray()
            .OrderByDescending(r => r.GetProperty("position").GetInt32())
            .ThenBy(r => ulong.Parse(r.GetProperty("id").GetString()!));
        // Match SAFE in cogs/onboarding.py. Exclude new permission bits by default.
        int[] bits = [0,6,8,9,10,11,12,14,15,16,18,20,21,25,26,31,32,35,36,37,38,39,42,45,46,49];
        var safe = bits.Aggregate(0UL, (mask, bit) => mask | (1UL << bit));
        bool belowBot = false, belowActor = owner;
        foreach (var role in roles)
        {
            var id = role.GetProperty("id").GetString()!;
            if (belowBot && belowActor && id != guildId && !role.GetProperty("managed").GetBoolean()
                && ulong.TryParse(role.GetProperty("permissions").GetString(), out var flags) && (flags & ~safe) == 0)
                choices.Roles.Add(new(id, role.GetProperty("name").GetString()!));
            belowBot |= botRoles.Contains(id);
            belowActor |= actorRoles.Contains(id);
        }
    }
}

public sealed record OnboardingConfig(bool Panel, string Channel, string Rules, string Link,
    bool Verify, string VerifyRole, bool Auto, string AutoRole)
{
    public string? Validate(OnboardingChoices choices)
    {
        if (Rules == null || Channel == null || Link == null || VerifyRole == null || AutoRole == null ||
            Rules.Length > 1500 || Link.Length > 300 || (Panel && string.IsNullOrWhiteSpace(Rules)))
            return "啟用面板須填寫規則，規則限 1500 字，連結限 300 字。";
        if (Link.Length > 0 && (!Uri.TryCreate(Link, UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || Link.Any(c => char.IsWhiteSpace(c) || c is '<' or '>')))
            return "請輸入有效的 HTTPS 連結。";
        if ((Panel || Channel != "") && !choices.Channels.Any(c => c.Id == Channel))
            return "請選擇 Bot 可傳送訊息及讀取歷史的規則頻道。";
        if (Verify && !Panel) return "驗證須先啟用規則面板。";
        if (((Verify || VerifyRole != "") && !choices.Roles.Any(r => r.Id == VerifyRole)) ||
            ((Auto || AutoRole != "") && !choices.Roles.Any(r => r.Id == AutoRole)))
            return "請選擇有效的身分組，並確認管理身分組權限與角色階層。";
        if (Auto && Verify && AutoRole == VerifyRole) return "入群組與驗證組不可相同。";
        return null;
    }
}

internal static class OnboardingApi
{
    private sealed record Save(Guid? Revision, OnboardingConfig Config);
    private sealed record Row(Guid Revision, OnboardingConfig Config, string Status, string? Detail,
        string? Join_Result, string? Verify_Result);

    public static void Map(WebApplication app, Func<HttpContext, Task<UserAuthContext>> extract)
    {
        app.MapMethods("/api/guilds/{guildId}/onboarding", ["GET", "PUT"], async Task<IResult> (
            string guildId, HttpContext http, IAntiforgery csrf, IDiscordPermissionService permissions,
            IOptions<SupabaseOptions> options, IHttpClientFactory factory, CancellationToken ct) =>
        {
            var user = await extract(http);
            if (!user.IsAuthenticated) return Results.Unauthorized();
            var writing = HttpMethods.IsPut(http.Request.Method);
            if (writing && !await csrf.IsRequestValidAsync(http)) return Results.BadRequest();
            if (!ulong.TryParse(guildId, out var id) || id.ToString() != guildId ||
                !(await permissions.CheckGuildManageAccessAsync(user, guildId, ct)).Allowed)
                return Results.StatusCode(403);
            if (!options.Value.IsConfigured || permissions is not IOnboardingChoices provider)
                return Results.Json(new { error = "入群引導尚未連接 Supabase 或 Discord。" }, statusCode: 503);

            try
            {
                Save? save = null;
                if (writing)
                {
                    save = await http.Request.ReadFromJsonAsync<Save>(ct);
                    if (save?.Config == null) return Results.BadRequest();
                }
                var choices = await provider.ChoicesAsync(guildId, user.UserId, ct);
                var insert = writing && save?.Revision == null;
                var path = "/rest/v1/guild_onboarding";
                if (!insert) path += $"?guild_id=eq.{guildId}";
                if (save?.Revision != null) path += $"&revision=eq.{save.Revision}";
                using var req = SupabaseWelcomePersistenceBackend.CreateRequest(options.Value,
                    !writing ? HttpMethod.Get : insert ? HttpMethod.Post : HttpMethod.Patch, path);
                if (save != null)
                {
                    if (save.Config.Validate(choices) is string error) return Results.BadRequest(new { error });
                    req.Headers.Add("Prefer", "return=representation");
                    req.Content = JsonContent.Create(new {
                        guild_id = guildId, revision = Guid.NewGuid(), actor_id = user.UserId,
                        config = save.Config, status = "pending", detail = (string?)null,
                        join_result = (string?)null, verify_result = (string?)null, lease_until = (string?)null
                    });
                }
                using var client = factory.CreateClient("SupabaseRest");
                using var response = await client.SendAsync(req, ct);
                if (response.StatusCode == System.Net.HttpStatusCode.Conflict) return Results.Conflict();
                response.EnsureSuccessStatusCode();
                var row = (await response.Content.ReadFromJsonAsync<Row[]>(ct))!.SingleOrDefault();
                if (writing && row == null) return Results.Conflict();
                return Results.Ok(new { guildId, choices, row });
            }
            catch (Exception ex) when (!ct.IsCancellationRequested &&
                ex is HttpRequestException or JsonException or OperationCanceledException or InvalidOperationException)
            {
                app.Logger.LogWarning("Onboarding request failed ({Kind})", ex.GetType().Name);
                return Results.Json(new { error = "無法存取 Discord 或入群設定，請稍後重新讀取。" }, statusCode: 503);
            }
        });
    }
}
