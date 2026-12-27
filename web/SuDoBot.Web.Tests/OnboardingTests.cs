using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using SuDoBot.Web.Configuration;
using SuDoBot.Web.Services;

internal sealed partial class PortalTestSuite
{
    private sealed class OnboardingFixture : HttpMessageHandler
    {
        public string Rows = "[]";
        public bool Offline;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == "/rest/v1/guild_onboarding")
            {
                if (Offline) return new(HttpStatusCode.ServiceUnavailable);
                if (request.Method == HttpMethod.Post)
                    Rows = "[" + await request.Content!.ReadAsStringAsync(ct) + "]";
                if (request.Method == HttpMethod.Patch)
                {
                    Assert(uri.Query.Contains("guild_id=eq.1001&revision=eq."), "CAS is scoped to guild and version");
                    return new(HttpStatusCode.OK) { Content = new StringContent("[]") };
                }
                return new(HttpStatusCode.OK) { Content = new StringContent(Rows) };
            }
            string? json = uri.AbsolutePath switch
            {
                "/api/v10/users/@me/guilds" => """[{"id":"1001","name":"Alpha"}]""",
                "/api/v10/users/@me" => """{"id":"888"}""",
                "/api/v10/guilds/1001" => """
                    {"id":"1001","name":"Alpha","owner_id":"101","roles":[
                      {"id":"1001","position":0,"permissions":"68608","managed":false},
                      {"id":"200","position":5,"permissions":"268435456","managed":true},
                      {"id":"201","position":4,"permissions":"0","managed":false,"name":"High"},
                      {"id":"202","position":3,"permissions":"8","managed":false},
                      {"id":"203","position":2,"permissions":"32","managed":false},
                      {"id":"204","position":1,"permissions":"0","managed":false,"name":"Member"}
                    ]}
                    """,
                "/api/v10/guilds/1001/members/888" => """{"roles":["200"]}""",
                "/api/v10/guilds/1001/members/102" => """{"roles":["202"]}""",
                "/api/v10/guilds/1001/channels" => """[{"id":"1101","type":0,"name":"rules"}]""",
                _ => null
            };
            return json == null ? new(HttpStatusCode.NotFound) : new(HttpStatusCode.OK) { Content = new StringContent(json) };
        }
    }

    private async Task TestOnboardingAsync()
    {
        var fixture = new OnboardingFixture();
        await using var h = await TestServerHarness.StartAsync(services =>
        {
            services.Configure<SupabaseOptions>(o => { o.Url = "https://db.test"; o.ServiceRoleKey = "fixture"; });
            services.Configure<DiscordOptions>(o => { o.BotToken = "fixture"; o.ApiBaseUrl = "https://discord.test/api/v10"; });
            services.AddScoped<IDiscordPermissionService, DiscordApiPermissionService>();
            services.AddHttpClient("DiscordApi").ConfigurePrimaryHttpMessageHandler(() => fixture);
            services.AddHttpClient("SupabaseRest").ConfigurePrimaryHttpMessageHandler(() => fixture);
        });
        const string path = "/api/guilds/1001/onboarding";
        Assert((await h.Client.GetAsync(path)).StatusCode == HttpStatusCode.Unauthorized, "Anonymous denied");
        var csrf = await h.FetchCsrfTokenAsync("102");
        h.Client.DefaultRequestHeaders.Add(TestHeaderAuthHandler.UserIdHeader, "102");
        Assert((await h.Client.GetAsync("/api/guilds/2002/onboarding")).StatusCode == HttpStatusCode.Forbidden, "Wrong guild");
        var page = await h.Client.GetStringAsync("/?mode=server&tab=onboarding");
        Assert(page.Contains("onboarding-form") && page.Contains("welcome-form"), "Shared welcome form");
        var initial = await h.Client.GetFromJsonAsync<JsonElement>(path);
        Assert(initial.GetProperty("row").ValueKind == JsonValueKind.Null, "Initially disabled");
        var roles = initial.GetProperty("choices").GetProperty("roles");
        Assert(roles.GetArrayLength() == 1 && roles[0].GetProperty("id").GetString() == "204", "Only safe lower roles");
        var config = new OnboardingConfig(true, "1101", "Rules", "", true, "204", false, "");
        Assert((await h.Client.PutAsJsonAsync(path, new { config })).StatusCode == HttpStatusCode.BadRequest, "CSRF");
        h.Client.DefaultRequestHeaders.Add("RequestVerificationToken", csrf);
        foreach (var invalid in new[] { config with { Channel = "2201" }, config with { VerifyRole = "201" },
            config with { Auto = true, AutoRole = "204" }, config with { Link = "http://invalid.test" } })
            Assert((await h.Client.PutAsJsonAsync(path, new { config = invalid })).StatusCode == HttpStatusCode.BadRequest, "Invalid choice");
        var saved = await h.Client.PutAsJsonAsync(path, new { config });
        Assert(saved.IsSuccessStatusCode && fixture.Rows.Contains("pending"), "Saved pending");
        Assert((await h.Client.PutAsJsonAsync(path, new { config, revision = Guid.NewGuid() })).StatusCode == HttpStatusCode.Conflict, "Stale revision");
        fixture.Offline = true;
        Assert((await h.Client.GetAsync(path)).StatusCode == HttpStatusCode.ServiceUnavailable, "Read error");
        Assert((await h.Client.PutAsJsonAsync(path, new { config })).StatusCode == HttpStatusCode.ServiceUnavailable, "Write error");
    }
}
