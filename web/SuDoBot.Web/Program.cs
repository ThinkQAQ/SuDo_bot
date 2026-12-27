using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;
using SuDoBot.Web.Configuration;
using SuDoBot.Web.Models;
using SuDoBot.Web.Services;

var app = SuDoBot.Web.PortalAppHost.BuildApp(args);
app.Run();

namespace SuDoBot.Web
{
    public static class PortalAppHost
    {
        public const string CookieScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        public const string DiscordScheme = "Discord";
        public const string BotSecretHeaderName = "X-Bot-Shared-Secret";

        public static WebApplication BuildApp(
            string[] args,
            IDictionary<string, string?>? configOverrides = null,
            Action<IServiceCollection>? configureTestServices = null,
            bool loadDotEnv = true)
        {
            var builder = WebApplication.CreateBuilder(args);

            var explicitUrls = builder.Configuration["urls"] ?? Environment.GetEnvironmentVariable("ASPNETCORE_URLS");
            var renderPort = Environment.GetEnvironmentVariable("PORT");
            if (string.IsNullOrWhiteSpace(explicitUrls) &&
                !string.IsNullOrWhiteSpace(renderPort) &&
                int.TryParse(renderPort.Trim(), out var parsedPort) &&
                parsedPort is > 0 and <= 65535)
            {
                builder.WebHost.UseUrls($"http://0.0.0.0:{parsedPort}");
            }

            if (loadDotEnv)
            {
                var fallbackValues = DotEnvConfigurationLoader.LoadFallbackValues(builder.Environment.ContentRootPath);
                var nonOverriding = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                foreach (var (k, v) in fallbackValues)
                {
                    if (string.IsNullOrWhiteSpace(builder.Configuration[k]))
                    {
                        nonOverriding[k] = v;
                    }
                }

                if (nonOverriding.Count > 0)
                {
                    builder.Configuration.AddInMemoryCollection(nonOverriding);
                }
            }

            if (configOverrides is not null)
            {
                builder.Configuration.AddInMemoryCollection(configOverrides);
            }

            builder.Services.Configure<DiscordOptions>(builder.Configuration.GetSection(DiscordOptions.SectionName));
            builder.Services.Configure<SupabaseOptions>(builder.Configuration.GetSection(SupabaseOptions.SectionName));
            builder.Services.Configure<PortalRuntimeOptions>(builder.Configuration.GetSection(PortalRuntimeOptions.SectionName));

            var configuredStatePath = builder.Configuration[$"{PortalRuntimeOptions.SectionName}:StateFilePath"] ?? "App_Data/portal-state.json";
            var fullStatePath = Path.IsPathRooted(configuredStatePath)
                ? configuredStatePath
                : Path.GetFullPath(Path.Combine(builder.Environment.ContentRootPath, configuredStatePath));
            var dpKeysDir = Path.Combine(
                Path.GetDirectoryName(fullStatePath) ?? builder.Environment.ContentRootPath,
                "dataprotection-keys");
            Directory.CreateDirectory(dpKeysDir);
            builder.Services.AddDataProtection()
                .SetApplicationName("SuDoBot.Web")
                .PersistKeysToFileSystem(new DirectoryInfo(dpKeysDir));

            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddSingleton<ServerSideTicketStore>();
            builder.Services.AddHttpClient("SupabaseRest", client =>
            {
                client.Timeout = TimeSpan.FromSeconds(10);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("SuDoBotPortal/1.0");
            });

            var supabaseUrl = builder.Configuration[$"{SupabaseOptions.SectionName}:Url"];
            var supabaseKey = builder.Configuration[$"{SupabaseOptions.SectionName}:ServiceRoleKey"];
            if (!string.IsNullOrWhiteSpace(supabaseUrl) && !string.IsNullOrWhiteSpace(supabaseKey))
            {
                builder.Services.AddSingleton<IWelcomePersistenceBackend, SupabaseWelcomePersistenceBackend>();
            }
            else
            {
                builder.Services.AddSingleton<IWelcomePersistenceBackend, FileWelcomePersistenceBackend>();
            }

            builder.Services.AddSingleton<PortalStateStore>();
            builder.Services.AddHttpClient("DiscordApi", client =>
            {
                client.Timeout = TimeSpan.FromSeconds(10);
                client.DefaultRequestHeaders.UserAgent.ParseAdd("SuDoBotPortal/1.0");
            });
            builder.Services.AddScoped<IDiscordPermissionService, DiscordApiPermissionService>();

            builder.Services.AddAntiforgery(options =>
            {
                options.HeaderName = "RequestVerificationToken";
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Lax;
            });

            var authBuilder = builder.Services.AddAuthentication(options =>
            {
                options.DefaultScheme = CookieScheme;
                options.DefaultChallengeScheme = DiscordScheme;
            })
            .AddCookie(CookieScheme, options =>
            {
                options.Cookie.Name = "SuDoBot.Portal.Session";
                options.Cookie.HttpOnly = true;
                options.Cookie.SameSite = SameSiteMode.Lax;
                options.ExpireTimeSpan = TimeSpan.FromHours(8);
                options.SlidingExpiration = true;
                options.Events.OnRedirectToLogin = ctx =>
                {
                    if (ctx.Request.Path.StartsWithSegments("/api"))
                    {
                        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        return Task.CompletedTask;
                    }
                    ctx.Response.Redirect("/");
                    return Task.CompletedTask;
                };
            });

            builder.Services.AddOptions<CookieAuthenticationOptions>(CookieScheme)
                .Configure<ServerSideTicketStore>((options, store) =>
                {
                    options.SessionStore = store;
                });

            var clientId = builder.Configuration[$"{DiscordOptions.SectionName}:ClientId"];
            var clientSecret = builder.Configuration[$"{DiscordOptions.SectionName}:ClientSecret"];
            if (!string.IsNullOrWhiteSpace(clientId) && !string.IsNullOrWhiteSpace(clientSecret))
            {
                authBuilder.AddOAuth(DiscordScheme, options =>
                {
                    options.ClientId = clientId.Trim();
                    options.ClientSecret = clientSecret.Trim();
                    options.CallbackPath = "/signin-discord";
                    options.AuthorizationEndpoint = "https://discord.com/oauth2/authorize";
                    options.TokenEndpoint = "https://discord.com/api/oauth2/token";
                    options.UserInformationEndpoint = "https://discord.com/api/v10/users/@me";
                    options.Scope.Clear();
                    options.Scope.Add("identify");
                    options.Scope.Add("guilds");
                    options.SaveTokens = true;

                    options.ClaimActions.MapJsonKey(ClaimTypes.NameIdentifier, "id");
                    options.ClaimActions.MapJsonKey(ClaimTypes.Name, "username");
                    options.ClaimActions.MapJsonKey("urn:discord:global_name", "global_name");

                    options.Events = new OAuthEvents
                    {
                        OnCreatingTicket = async context =>
                        {
                            using var request = new HttpRequestMessage(HttpMethod.Get, context.Options.UserInformationEndpoint);
                            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", context.AccessToken);

                            using var response = await context.Backchannel.SendAsync(
                                request,
                                HttpCompletionOption.ResponseHeadersRead,
                                context.HttpContext.RequestAborted);
                            response.EnsureSuccessStatusCode();

                            using var user = JsonDocument.Parse(await response.Content.ReadAsStringAsync(context.HttpContext.RequestAborted));
                            context.RunClaimActions(user.RootElement);
                        },
                        OnRemoteFailure = context =>
                        {
                            context.Response.Redirect("/?error=oauth_failed");
                            context.HandleResponse();
                            return Task.CompletedTask;
                        }
                    };
                });
            }

            builder.Services.Configure<ForwardedHeadersOptions>(options =>
            {
                options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
                options.KnownNetworks.Clear();
                options.KnownProxies.Clear();
            });

            builder.Services.AddAuthorization();

            configureTestServices?.Invoke(builder.Services);

            var app = builder.Build();

            app.UseForwardedHeaders();
            app.UseAuthentication();
            app.UseAuthorization();

            MapPortalEndpoints(app);

            return app;
        }

        private static void MapPortalEndpoints(WebApplication app)
        {
            // --- Unified Entry UI ---
            app.MapGet("/", async (
                HttpContext httpContext,
                IOptions<DiscordOptions> discordOptions,
                IDiscordPermissionService permissionService,
                PortalStateStore stateStore,
                IAntiforgery antiforgery,
                CancellationToken ct) =>
            {
                var oauthConfigured =
                    !string.IsNullOrWhiteSpace(discordOptions.Value.ClientId) &&
                    !string.IsNullOrWhiteSpace(discordOptions.Value.ClientSecret);

                var userCtx = await ExtractUserContextAsync(httpContext);
                if (!userCtx.IsAuthenticated)
                {
                    var errCode = httpContext.Request.Query["error"].ToString();
                    var errText = errCode == "oauth_failed" ? "Discord OAuth 登入驗證失敗或已取消，請重試。" : null;
                    return Results.Content(
                        PortalPageRenderer.RenderLoginPage(oauthConfigured, errText),
                        "text/html; charset=utf-8");
                }

                var csrfTokens = antiforgery.GetAndStoreTokens(httpContext);
                var csrfToken = csrfTokens.RequestToken ?? string.Empty;

                var isOwner = permissionService.IsBotOwner(userCtx.UserId);
                var manageableGuilds = await permissionService.GetManageableGuildsAsync(userCtx, ct);
                var requestedMode = httpContext.Request.Query["mode"].ToString().Trim().ToLowerInvariant();

                // Explicit request to owner mode by a non-owner MUST be rejected by backend (Acceptance Criterion 1)
                if (requestedMode == "owner" && !isOwner)
                {
                    return Results.Content(
                        PortalPageRenderer.RenderForbiddenPage(
                            "存取被拒（403）",
                            "您的帳號不具備 Bot 擁有者權限，無法存取擁有者後台。",
                            isAuthenticated: true,
                            username: $"{userCtx.Username} ({userCtx.UserId})",
                            csrfToken: csrfToken),
                        "text/html; charset=utf-8",
                        statusCode: StatusCodes.Status403Forbidden);
                }

                if (!isOwner && manageableGuilds.Count == 0)
                {
                    return Results.Content(
                        PortalPageRenderer.RenderNoPermissionPage(userCtx.Username, userCtx.UserId, csrfToken),
                        "text/html; charset=utf-8");
                }

                var effectiveMode = requestedMode switch
                {
                    "owner" => "owner",
                    "server" => "server",
                    _ => manageableGuilds.Count > 0 ? "server" : "owner"
                };

                var activeTab = httpContext.Request.Query["tab"].ToString().Trim().ToLowerInvariant();

                if (effectiveMode == "owner")
                {
                    var ownerTab = activeTab is "guilds" or "failures" ? activeTab : "overview";
                    var dashboard = await stateStore.GetOwnerDashboardAsync(ct);
                    return Results.Content(
                        PortalPageRenderer.RenderOwnerPortalPage(
                            userCtx.Username,
                            userCtx.UserId,
                            hasManageableGuilds: manageableGuilds.Count > 0,
                            dashboard,
                            csrfToken,
                            ownerTab),
                        "text/html; charset=utf-8");
                }

                var serverTab = activeTab switch
                {
                    "welcome" or "welcome-leave" => "welcome",
                    "message-logs" => "message-logs",
                    "ticket-center" or "tickets" => "ticket-center",
                    _ => "overview"
                };
                return Results.Content(
                    PortalPageRenderer.RenderServerPortalPage(
                        userCtx.Username,
                        userCtx.UserId,
                        isOwner,
                        manageableGuilds,
                        csrfToken,
                        serverTab),
                    "text/html; charset=utf-8");
            });

            // --- Auth Endpoints ---
            app.MapGet("/auth/login", (IOptions<DiscordOptions> discordOptions) =>
            {
                if (string.IsNullOrWhiteSpace(discordOptions.Value.ClientId) ||
                    string.IsNullOrWhiteSpace(discordOptions.Value.ClientSecret))
                {
                    return Results.Problem(
                        title: "Discord OAuth2 未設定",
                        detail: "伺服器端尚未設定 DISCORD_CLIENT_ID 或 DISCORD_CLIENT_SECRET。",
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }

                return Results.Challenge(
                    new AuthenticationProperties { RedirectUri = "/" },
                    [DiscordScheme]);
            });

            app.MapPost("/auth/logout", async (HttpContext httpContext, IAntiforgery antiforgery) =>
            {
                try
                {
                    await antiforgery.ValidateRequestAsync(httpContext);
                }
                catch (AntiforgeryValidationException)
                {
                    return Results.BadRequest(new { error = "CSRF 驗證失敗，請重新整理頁面再試。" });
                }

                await httpContext.SignOutAsync(CookieScheme);
                return Results.Redirect("/");
            });

            // --- Session Identity & Mode Capability API ---
            app.MapGet("/api/me", async (
                HttpContext httpContext,
                IDiscordPermissionService permissionService,
                CancellationToken ct) =>
            {
                var userCtx = await ExtractUserContextAsync(httpContext);
                if (!userCtx.IsAuthenticated)
                {
                    return Results.Json(new { error = "尚未登入" }, statusCode: StatusCodes.Status401Unauthorized);
                }

                var isOwner = permissionService.IsBotOwner(userCtx.UserId);
                var manageableGuilds = await permissionService.GetManageableGuildsAsync(userCtx, ct);

                return Results.Ok(new
                {
                    userId = userCtx.UserId,
                    username = userCtx.Username,
                    isBotOwner = isOwner,
                    canManageServers = manageableGuilds.Count > 0,
                    availableModes = BuildAvailableModes(isOwner, manageableGuilds.Count > 0),
                    manageableGuilds
                });
            });

            // --- Bot Owner Read-Only Dashboard API ---
            app.MapGet("/api/owner/dashboard", async (
                HttpContext httpContext,
                IDiscordPermissionService permissionService,
                PortalStateStore stateStore,
                CancellationToken ct) =>
            {
                var userCtx = await ExtractUserContextAsync(httpContext);
                if (!userCtx.IsAuthenticated)
                {
                    return Results.Json(new { error = "尚未登入" }, statusCode: StatusCodes.Status401Unauthorized);
                }

                if (!permissionService.IsBotOwner(userCtx.UserId))
                {
                    return Results.Json(
                        new { error = "權限不足：僅限 Bot 擁有者檢視擁有者後台。" },
                        statusCode: StatusCodes.Status403Forbidden);
                }

                var dashboard = await stateStore.GetOwnerDashboardAsync(ct);
                return Results.Ok(dashboard);
            });

            app.MapMethods("/api/owner/dashboard", ["POST", "PUT", "PATCH", "DELETE"], () =>
                Results.Json(
                    new { error = "擁有者後台為唯讀介面，不允許修改操作。" },
                    statusCode: StatusCodes.Status405MethodNotAllowed));

            // --- Server Management APIs ---
            app.MapGet("/api/guilds", async (
                HttpContext httpContext,
                IDiscordPermissionService permissionService,
                CancellationToken ct) =>
            {
                var userCtx = await ExtractUserContextAsync(httpContext);
                if (!userCtx.IsAuthenticated)
                {
                    return Results.Json(new { error = "尚未登入" }, statusCode: StatusCodes.Status401Unauthorized);
                }

                var guilds = await permissionService.GetManageableGuildsAsync(userCtx, ct);
                return Results.Ok(new { guilds });
            });

            app.MapGet("/api/guilds/{guildId}/welcome", async (
                string guildId,
                HttpContext httpContext,
                IDiscordPermissionService permissionService,
                PortalStateStore stateStore,
                IOptions<DiscordOptions> discordOptions,
                IOptions<SupabaseOptions> supabaseOptions,
                IOptions<PortalRuntimeOptions> portalOptions,
                ILoggerFactory loggerFactory,
                CancellationToken ct) =>
            {
                var userCtx = await ExtractUserContextAsync(httpContext);
                if (!userCtx.IsAuthenticated)
                {
                    return Results.Json(new { error = "尚未登入" }, statusCode: StatusCodes.Status401Unauthorized);
                }

                var access = await permissionService.CheckGuildManageAccessAsync(userCtx, guildId, ct);
                if (!access.Allowed)
                {
                    return Results.Json(
                        new { error = access.DenialReason ?? "無權存取此伺服器設定" },
                        statusCode: StatusCodes.Status403Forbidden);
                }

                try
                {
                    var liveChannels = await permissionService.TryGetLiveGuildChannelsAsync(guildId, ct);
                    var view = await stateStore.GetGuildWelcomeViewAsync(guildId, access.GuildName, liveChannels, ct);
                    return Results.Ok(view);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    LogRedactedPersistenceFailure(
                        loggerFactory.CreateLogger("SuDoBot.Web.WelcomeApi"),
                        ex,
                        operation: "GET /api/guilds/{guildId}/welcome",
                        guildId: guildId,
                        traceId: httpContext.TraceIdentifier,
                        discordOptions.Value,
                        supabaseOptions.Value,
                        portalOptions.Value);

                    return Results.Json(
                        new
                        {
                            error = "暫時無法讀取設定",
                            traceId = httpContext.TraceIdentifier
                        },
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }
            });

            app.MapPut("/api/guilds/{guildId}/welcome", async (
                string guildId,
                SaveWelcomeSettingRequest request,
                HttpContext httpContext,
                IAntiforgery antiforgery,
                IDiscordPermissionService permissionService,
                PortalStateStore stateStore,
                IOptions<DiscordOptions> discordOptions,
                IOptions<SupabaseOptions> supabaseOptions,
                IOptions<PortalRuntimeOptions> portalOptions,
                ILoggerFactory loggerFactory,
                CancellationToken ct) =>
            {
                var userCtx = await ExtractUserContextAsync(httpContext);
                if (!userCtx.IsAuthenticated)
                {
                    return Results.Json(new { error = "尚未登入" }, statusCode: StatusCodes.Status401Unauthorized);
                }

                try
                {
                    await antiforgery.ValidateRequestAsync(httpContext);
                }
                catch (AntiforgeryValidationException)
                {
                    return Results.Json(
                        new { error = "CSRF 驗證失敗，請重新整理頁面後再試。" },
                        statusCode: StatusCodes.Status400BadRequest);
                }

                var access = await permissionService.CheckGuildManageAccessAsync(userCtx, guildId, ct);
                if (!access.Allowed)
                {
                    return Results.Json(
                        new { error = access.DenialReason ?? "無權修改此伺服器設定" },
                        statusCode: StatusCodes.Status403Forbidden);
                }

                // Backend validation of message & channel
                if (request.Enabled)
                {
                    var trimmedMsg = request.WelcomeMessage?.Trim() ?? string.Empty;
                    if (trimmedMsg.Length == 0)
                    {
                        return Results.Json(
                            new { error = "啟用歡迎訊息時，歡迎訊息內容不可為空白。" },
                            statusCode: StatusCodes.Status400BadRequest);
                    }

                    if (trimmedMsg.Length > 2000)
                    {
                        return Results.Json(
                            new { error = "歡迎訊息內容不可超過 2000 字元。" },
                            statusCode: StatusCodes.Status400BadRequest);
                    }

                    var trimmedChannel = request.ChannelId?.Trim() ?? string.Empty;
                    if (trimmedChannel.Length == 0)
                    {
                        return Results.Json(
                            new { error = "啟用歡迎訊息時，必須選擇有效的歡迎頻道。" },
                            statusCode: StatusCodes.Status400BadRequest);
                    }

                    var channelCheck = await permissionService.ValidateWelcomeChannelAsync(guildId, trimmedChannel, ct);
                    if (!channelCheck.Valid)
                    {
                        var reason = channelCheck.ErrorMessage ?? "指定的歡迎頻道無效或 Bot 無權發送訊息。";
                        try
                        {
                            await stateStore.RecordValidationFailureAsync(
                                guildId,
                                access.GuildName,
                                $"儲存驗證失敗（頻道 {trimmedChannel}）：{reason}",
                                ct);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            LogRedactedPersistenceFailure(
                                loggerFactory.CreateLogger("SuDoBot.Web.WelcomeApi"),
                                ex,
                                operation: "RecordValidationFailure",
                                guildId: guildId,
                                traceId: httpContext.TraceIdentifier,
                                discordOptions.Value,
                                supabaseOptions.Value,
                                portalOptions.Value);
                        }
                        return Results.Json(new { error = reason }, statusCode: StatusCodes.Status400BadRequest);
                    }
                }
                else if (!string.IsNullOrEmpty(request.WelcomeMessage) && request.WelcomeMessage.Trim().Length > 2000)
                {
                    return Results.Json(
                        new { error = "歡迎訊息內容不可超過 2000 字元。" },
                        statusCode: StatusCodes.Status400BadRequest);
                }

                try
                {
                    var updated = await stateStore.SavePendingWelcomeAsync(
                        guildId,
                        access.GuildName,
                        request,
                        userCtx.UserId,
                        ct);
                    return Results.Ok(updated);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    LogRedactedPersistenceFailure(
                        loggerFactory.CreateLogger("SuDoBot.Web.WelcomeApi"),
                        ex,
                        operation: "PUT /api/guilds/{guildId}/welcome",
                        guildId: guildId,
                        traceId: httpContext.TraceIdentifier,
                        discordOptions.Value,
                        supabaseOptions.Value,
                        portalOptions.Value);

                    return Results.Json(
                        new
                        {
                            error = "暫時無法儲存設定，請稍後再試。",
                            traceId = httpContext.TraceIdentifier
                        },
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }
            });

            app.MapGet("/api/guilds/{guildId}/leave", async (
                string guildId,
                HttpContext httpContext,
                IDiscordPermissionService permissionService,
                PortalStateStore stateStore,
                IOptions<DiscordOptions> discordOptions,
                IOptions<SupabaseOptions> supabaseOptions,
                IOptions<PortalRuntimeOptions> portalOptions,
                ILoggerFactory loggerFactory,
                CancellationToken ct) =>
            {
                var userCtx = await ExtractUserContextAsync(httpContext);
                if (!userCtx.IsAuthenticated)
                {
                    return Results.Json(new { error = "尚未登入" }, statusCode: StatusCodes.Status401Unauthorized);
                }

                var access = await permissionService.CheckGuildManageAccessAsync(userCtx, guildId, ct);
                if (!access.Allowed)
                {
                    return Results.Json(
                        new { error = access.DenialReason ?? "無權存取此伺服器設定" },
                        statusCode: StatusCodes.Status403Forbidden);
                }

                try
                {
                    var liveChannels = await permissionService.TryGetLiveGuildChannelsAsync(guildId, ct);
                    var view = await stateStore.GetGuildLeaveViewAsync(guildId, access.GuildName, liveChannels, ct);
                    return Results.Ok(view);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    LogRedactedPersistenceFailure(
                        loggerFactory.CreateLogger("SuDoBot.Web.LeaveApi"),
                        ex,
                        operation: "GET /api/guilds/{guildId}/leave",
                        guildId: guildId,
                        traceId: httpContext.TraceIdentifier,
                        discordOptions.Value,
                        supabaseOptions.Value,
                        portalOptions.Value);

                    return Results.Json(
                        new
                        {
                            error = "暫時無法讀取離開通知設定",
                            traceId = httpContext.TraceIdentifier
                        },
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }
            });

            app.MapPut("/api/guilds/{guildId}/leave", async (
                string guildId,
                SaveLeaveSettingRequest request,
                HttpContext httpContext,
                IAntiforgery antiforgery,
                IDiscordPermissionService permissionService,
                PortalStateStore stateStore,
                IOptions<DiscordOptions> discordOptions,
                IOptions<SupabaseOptions> supabaseOptions,
                IOptions<PortalRuntimeOptions> portalOptions,
                ILoggerFactory loggerFactory,
                CancellationToken ct) =>
            {
                var userCtx = await ExtractUserContextAsync(httpContext);
                if (!userCtx.IsAuthenticated)
                {
                    return Results.Json(new { error = "尚未登入" }, statusCode: StatusCodes.Status401Unauthorized);
                }

                try
                {
                    await antiforgery.ValidateRequestAsync(httpContext);
                }
                catch (AntiforgeryValidationException)
                {
                    return Results.Json(
                        new { error = "CSRF 驗證失敗，請重新整理頁面後再試。" },
                        statusCode: StatusCodes.Status400BadRequest);
                }

                var access = await permissionService.CheckGuildManageAccessAsync(userCtx, guildId, ct);
                if (!access.Allowed)
                {
                    return Results.Json(
                        new { error = access.DenialReason ?? "無權修改此伺服器設定" },
                        statusCode: StatusCodes.Status403Forbidden);
                }

                if (request.Enabled)
                {
                    var trimmedChannel = request.ChannelId?.Trim() ?? string.Empty;
                    if (trimmedChannel.Length == 0)
                    {
                        return Results.Json(
                            new { error = "啟用離開通知時，必須選擇有效的離開通知頻道。" },
                            statusCode: StatusCodes.Status400BadRequest);
                    }

                    var channelCheck = await permissionService.ValidateWelcomeChannelAsync(guildId, trimmedChannel, ct);
                    if (!channelCheck.Valid)
                    {
                        var reason = channelCheck.ErrorMessage ?? "指定的離開通知頻道無效或 Bot 無權發送訊息。";
                        try
                        {
                            await stateStore.RecordValidationFailureAsync(
                                guildId,
                                access.GuildName,
                                $"[離開通知] 儲存驗證失敗（頻道 {trimmedChannel}）：{reason}",
                                ct);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            LogRedactedPersistenceFailure(
                                loggerFactory.CreateLogger("SuDoBot.Web.LeaveApi"),
                                ex,
                                operation: "RecordLeaveValidationFailure",
                                guildId: guildId,
                                traceId: httpContext.TraceIdentifier,
                                discordOptions.Value,
                                supabaseOptions.Value,
                                portalOptions.Value);
                        }
                        return Results.Json(new { error = reason }, statusCode: StatusCodes.Status400BadRequest);
                    }
                }

                try
                {
                    var updated = await stateStore.SavePendingLeaveAsync(
                        guildId,
                        access.GuildName,
                        request,
                        userCtx.UserId,
                        ct);
                    return Results.Ok(updated);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    LogRedactedPersistenceFailure(
                        loggerFactory.CreateLogger("SuDoBot.Web.LeaveApi"),
                        ex,
                        operation: "PUT /api/guilds/{guildId}/leave",
                        guildId: guildId,
                        traceId: httpContext.TraceIdentifier,
                        discordOptions.Value,
                        supabaseOptions.Value,
                        portalOptions.Value);

                    return Results.Json(
                        new
                        {
                            error = "暫時無法儲存離開通知設定，請稍後再試。",
                            traceId = httpContext.TraceIdentifier
                        },
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }
            });

            app.MapGet("/api/guilds/{guildId}/message-logs", async (
                string guildId,
                HttpContext httpContext,
                IDiscordPermissionService permissionService,
                PortalStateStore stateStore,
                IOptions<DiscordOptions> discordOptions,
                IOptions<SupabaseOptions> supabaseOptions,
                IOptions<PortalRuntimeOptions> portalOptions,
                ILoggerFactory loggerFactory,
                CancellationToken ct) =>
            {
                var userCtx = await ExtractUserContextAsync(httpContext);
                if (!userCtx.IsAuthenticated)
                {
                    return Results.Json(new { error = "尚未登入" }, statusCode: StatusCodes.Status401Unauthorized);
                }

                var access = await permissionService.CheckGuildManageAccessAsync(userCtx, guildId, ct);
                if (!access.Allowed)
                {
                    return Results.Json(
                        new { error = access.DenialReason ?? "無權存取此伺服器設定" },
                        statusCode: StatusCodes.Status403Forbidden);
                }

                try
                {
                    var liveChannels = await permissionService.TryGetLiveGuildChannelsAsync(guildId, ct);
                    var view = await stateStore.GetGuildMessageLogViewAsync(guildId, access.GuildName, liveChannels, ct);
                    return Results.Ok(view);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    LogRedactedPersistenceFailure(
                        loggerFactory.CreateLogger("SuDoBot.Web.MessageLogsApi"),
                        ex,
                        operation: "GET /api/guilds/{guildId}/message-logs",
                        guildId: guildId,
                        traceId: httpContext.TraceIdentifier,
                        discordOptions.Value,
                        supabaseOptions.Value,
                        portalOptions.Value);

                    return Results.Json(
                        new
                        {
                            error = "暫時無法讀取訊息紀錄設定",
                            traceId = httpContext.TraceIdentifier
                        },
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }
            });

            app.MapPut("/api/guilds/{guildId}/message-logs", async (
                string guildId,
                SaveMessageLogSettingRequest request,
                HttpContext httpContext,
                IAntiforgery antiforgery,
                IDiscordPermissionService permissionService,
                PortalStateStore stateStore,
                IOptions<DiscordOptions> discordOptions,
                IOptions<SupabaseOptions> supabaseOptions,
                IOptions<PortalRuntimeOptions> portalOptions,
                ILoggerFactory loggerFactory,
                CancellationToken ct) =>
            {
                var userCtx = await ExtractUserContextAsync(httpContext);
                if (!userCtx.IsAuthenticated)
                {
                    return Results.Json(new { error = "尚未登入" }, statusCode: StatusCodes.Status401Unauthorized);
                }

                try
                {
                    await antiforgery.ValidateRequestAsync(httpContext);
                }
                catch (AntiforgeryValidationException)
                {
                    return Results.Json(
                        new { error = "CSRF 驗證失敗，請重新整理頁面後再試。" },
                        statusCode: StatusCodes.Status400BadRequest);
                }

                var access = await permissionService.CheckGuildManageAccessAsync(userCtx, guildId, ct);
                if (!access.Allowed)
                {
                    return Results.Json(
                        new { error = access.DenialReason ?? "無權修改此伺服器設定" },
                        statusCode: StatusCodes.Status403Forbidden);
                }

                var trimmedEdit = request.EditChannelId?.Trim() ?? string.Empty;
                var trimmedDelete = request.DeleteChannelId?.Trim() ?? string.Empty;
                var normalizedIgnored = ChannelListNormalizer.Normalize(request.IgnoredChannelIds);

                if (normalizedIgnored.Count > 200)
                {
                    return Results.Json(
                        new { error = "排除頻道數量不可超過 200 個。" },
                        statusCode: StatusCodes.Status400BadRequest);
                }

                if (trimmedEdit.Length > 0)
                {
                    var editCheck = await permissionService.ValidateWelcomeChannelAsync(guildId, trimmedEdit, ct);
                    if (!editCheck.Valid)
                    {
                        var reason = editCheck.ErrorMessage ?? "指定的訊息編輯紀錄頻道無效或 Bot 無權發送訊息。";
                        try
                        {
                            await stateStore.RecordValidationFailureAsync(
                                guildId,
                                access.GuildName,
                                $"[訊息紀錄] 編輯紀錄頻道驗證失敗（{trimmedEdit}）：{reason}",
                                ct);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            LogRedactedPersistenceFailure(
                                loggerFactory.CreateLogger("SuDoBot.Web.MessageLogsApi"),
                                ex,
                                operation: "RecordMessageLogValidationFailure",
                                guildId: guildId,
                                traceId: httpContext.TraceIdentifier,
                                discordOptions.Value,
                                supabaseOptions.Value,
                                portalOptions.Value);
                        }
                        return Results.Json(new { error = reason }, statusCode: StatusCodes.Status400BadRequest);
                    }
                }

                if (trimmedDelete.Length > 0)
                {
                    var deleteCheck = await permissionService.ValidateWelcomeChannelAsync(guildId, trimmedDelete, ct);
                    if (!deleteCheck.Valid)
                    {
                        var reason = deleteCheck.ErrorMessage ?? "指定的訊息刪除紀錄頻道無效或 Bot 無權發送訊息。";
                        try
                        {
                            await stateStore.RecordValidationFailureAsync(
                                guildId,
                                access.GuildName,
                                $"[訊息紀錄] 刪除紀錄頻道驗證失敗（{trimmedDelete}）：{reason}",
                                ct);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            LogRedactedPersistenceFailure(
                                loggerFactory.CreateLogger("SuDoBot.Web.MessageLogsApi"),
                                ex,
                                operation: "RecordMessageLogValidationFailure",
                                guildId: guildId,
                                traceId: httpContext.TraceIdentifier,
                                discordOptions.Value,
                                supabaseOptions.Value,
                                portalOptions.Value);
                        }
                        return Results.Json(new { error = reason }, statusCode: StatusCodes.Status400BadRequest);
                    }
                }

                foreach (var ignoredId in normalizedIgnored)
                {
                    var belongCheck = await permissionService.ValidateGuildTextChannelBelongsToGuildAsync(guildId, ignoredId, ct);
                    if (!belongCheck.Valid)
                    {
                        return Results.Json(
                            new { error = belongCheck.ErrorMessage ?? $"排除頻道 {ignoredId} 不屬於此伺服器。" },
                            statusCode: StatusCodes.Status400BadRequest);
                    }
                }

                try
                {
                    var updated = await stateStore.SavePendingMessageLogAsync(
                        guildId,
                        access.GuildName,
                        new SaveMessageLogSettingRequest
                        {
                            EditChannelId = trimmedEdit,
                            DeleteChannelId = trimmedDelete,
                            IgnoredChannelIds = normalizedIgnored
                        },
                        userCtx.UserId,
                        ct);
                    return Results.Ok(updated);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    LogRedactedPersistenceFailure(
                        loggerFactory.CreateLogger("SuDoBot.Web.MessageLogsApi"),
                        ex,
                        operation: "PUT /api/guilds/{guildId}/message-logs",
                        guildId: guildId,
                        traceId: httpContext.TraceIdentifier,
                        discordOptions.Value,
                        supabaseOptions.Value,
                        portalOptions.Value);

                    return Results.Json(
                        new
                        {
                            error = "暫時無法儲存訊息紀錄設定，請稍後再試。",
                            traceId = httpContext.TraceIdentifier
                        },
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }
            });

            // --- Ticket Center APIs ---
            app.MapGet("/api/guilds/{guildId}/tickets", async (
                string guildId,
                HttpContext httpContext,
                IDiscordPermissionService permissionService,
                PortalStateStore stateStore,
                IOptions<DiscordOptions> discordOptions,
                IOptions<SupabaseOptions> supabaseOptions,
                IOptions<PortalRuntimeOptions> portalOptions,
                ILoggerFactory loggerFactory,
                CancellationToken ct) =>
            {
                var userCtx = await ExtractUserContextAsync(httpContext);
                if (!userCtx.IsAuthenticated)
                {
                    return Results.Json(new { error = "尚未登入" }, statusCode: StatusCodes.Status401Unauthorized);
                }

                var access = await permissionService.CheckGuildManageAccessAsync(userCtx, guildId, ct);
                if (!access.Allowed)
                {
                    return Results.Json(
                        new { error = access.DenialReason ?? "無權存取此伺服器的工單中心" },
                        statusCode: StatusCodes.Status403Forbidden);
                }

                var statusFilter = httpContext.Request.Query["status"].ToString();
                var categoryFilter = httpContext.Request.Query["categoryId"].ToString();
                var rawTicketId = httpContext.Request.Query["ticketId"].ToString().Trim();
                long? parsedTicketId = null;
                if (rawTicketId.Length > 0)
                {
                    if (!long.TryParse(rawTicketId, out var tid) || tid <= 0)
                    {
                        return Results.Json(new { error = "無效的工單 ID 格式。" }, statusCode: StatusCodes.Status400BadRequest);
                    }
                    parsedTicketId = tid;
                }

                try
                {
                    var liveResources = await permissionService.TryGetLiveGuildTicketResourcesAsync(guildId, ct);
                    var view = await stateStore.GetGuildTicketCenterViewAsync(
                        guildId,
                        access.GuildName,
                        statusFilter,
                        categoryFilter,
                        parsedTicketId,
                        liveResources,
                        ct);
                    return Results.Ok(view);
                }
                catch (TicketLookupValidationException validationEx)
                {
                    return Results.Json(
                        new { error = validationEx.Message },
                        statusCode: validationEx.StatusCode);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    LogRedactedPersistenceFailure(
                        loggerFactory.CreateLogger("SuDoBot.Web.TicketsApi"),
                        ex,
                        operation: "GET /api/guilds/{guildId}/tickets",
                        guildId: guildId,
                        traceId: httpContext.TraceIdentifier,
                        discordOptions.Value,
                        supabaseOptions.Value,
                        portalOptions.Value);

                    return Results.Json(
                        new
                        {
                            error = "暫時無法讀取工單中心資料，請點擊「重新讀取」重試。",
                            traceId = httpContext.TraceIdentifier
                        },
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }
            });

            app.MapPut("/api/guilds/{guildId}/tickets/settings", async (
                string guildId,
                SaveTicketSettingsRequest request,
                HttpContext httpContext,
                IAntiforgery antiforgery,
                IDiscordPermissionService permissionService,
                PortalStateStore stateStore,
                IOptions<DiscordOptions> discordOptions,
                IOptions<SupabaseOptions> supabaseOptions,
                IOptions<PortalRuntimeOptions> portalOptions,
                ILoggerFactory loggerFactory,
                CancellationToken ct) =>
            {
                var userCtx = await ExtractUserContextAsync(httpContext);
                if (!userCtx.IsAuthenticated)
                {
                    return Results.Json(new { error = "尚未登入" }, statusCode: StatusCodes.Status401Unauthorized);
                }

                try
                {
                    await antiforgery.ValidateRequestAsync(httpContext);
                }
                catch (AntiforgeryValidationException)
                {
                    return Results.Json(
                        new { error = "CSRF 驗證失敗，請重新整理頁面後再試。" },
                        statusCode: StatusCodes.Status400BadRequest);
                }

                var access = await permissionService.CheckGuildManageAccessAsync(userCtx, guildId, ct);
                if (!access.Allowed)
                {
                    return Results.Json(
                        new { error = access.DenialReason ?? "無權修改此伺服器的工單中心設定" },
                        statusCode: StatusCodes.Status403Forbidden);
                }

                var validation = await permissionService.ValidateTicketSettingsAsync(
                    guildId,
                    request,
                    requireReadyForPublish: false,
                    ct);
                if (!validation.Valid)
                {
                    var reason = validation.ErrorMessage ?? "工單面板設定驗證失敗，請檢查欄位與 Bot 權限。";
                    try
                    {
                        await stateStore.RecordValidationFailureAsync(
                            guildId,
                            access.GuildName,
                            $"[工單中心] 儲存驗證失敗：{reason}",
                            ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        LogRedactedPersistenceFailure(
                            loggerFactory.CreateLogger("SuDoBot.Web.TicketsApi"),
                            ex,
                            operation: "RecordTicketValidationFailure",
                            guildId: guildId,
                            traceId: httpContext.TraceIdentifier,
                            discordOptions.Value,
                            supabaseOptions.Value,
                            portalOptions.Value);
                    }

                    return Results.Json(new { error = reason }, statusCode: StatusCodes.Status400BadRequest);
                }

                try
                {
                    var liveResources = await permissionService.TryGetLiveGuildTicketResourcesAsync(guildId, ct);
                    var updated = await stateStore.SaveTicketSettingsAsync(
                        guildId,
                        access.GuildName,
                        request,
                        userCtx.UserId,
                        liveResources,
                        ct);
                    return Results.Ok(updated);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    LogRedactedPersistenceFailure(
                        loggerFactory.CreateLogger("SuDoBot.Web.TicketsApi"),
                        ex,
                        operation: "PUT /api/guilds/{guildId}/tickets/settings",
                        guildId: guildId,
                        traceId: httpContext.TraceIdentifier,
                        discordOptions.Value,
                        supabaseOptions.Value,
                        portalOptions.Value);

                    return Results.Json(
                        new
                        {
                            error = "暫時無法儲存工單面板設定，請稍後再試。",
                            traceId = httpContext.TraceIdentifier
                        },
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }
            });

            app.MapPost("/api/guilds/{guildId}/tickets/publish", async (
                string guildId,
                HttpContext httpContext,
                IAntiforgery antiforgery,
                IDiscordPermissionService permissionService,
                PortalStateStore stateStore,
                IOptions<DiscordOptions> discordOptions,
                IOptions<SupabaseOptions> supabaseOptions,
                IOptions<PortalRuntimeOptions> portalOptions,
                ILoggerFactory loggerFactory,
                CancellationToken ct) =>
            {
                var userCtx = await ExtractUserContextAsync(httpContext);
                if (!userCtx.IsAuthenticated)
                {
                    return Results.Json(new { error = "尚未登入" }, statusCode: StatusCodes.Status401Unauthorized);
                }

                try
                {
                    await antiforgery.ValidateRequestAsync(httpContext);
                }
                catch (AntiforgeryValidationException)
                {
                    return Results.Json(
                        new { error = "CSRF 驗證失敗，請重新整理頁面後再試。" },
                        statusCode: StatusCodes.Status400BadRequest);
                }

                var access = await permissionService.CheckGuildManageAccessAsync(userCtx, guildId, ct);
                if (!access.Allowed)
                {
                    return Results.Json(
                        new { error = access.DenialReason ?? "無權發布此伺服器的工單面板" },
                        statusCode: StatusCodes.Status403Forbidden);
                }

                SaveTicketSettingsRequest? savedAsRequest;
                try
                {
                    savedAsRequest = await stateStore.GetSavedTicketSettingsAsRequestAsync(guildId, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    LogRedactedPersistenceFailure(
                        loggerFactory.CreateLogger("SuDoBot.Web.TicketsApi"),
                        ex,
                        operation: "POST /api/guilds/{guildId}/tickets/publish (read)",
                        guildId: guildId,
                        traceId: httpContext.TraceIdentifier,
                        discordOptions.Value,
                        supabaseOptions.Value,
                        portalOptions.Value);

                    return Results.Json(
                        new
                        {
                            error = "暫時無法讀取已儲存的工單面板設定，請稍後再試。",
                            traceId = httpContext.TraceIdentifier
                        },
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }

                if (savedAsRequest is null)
                {
                    return Results.Json(
                        new { error = "請先完成並儲存工單面板設定，再執行發布。" },
                        statusCode: StatusCodes.Status400BadRequest);
                }

                var validation = await permissionService.ValidateTicketSettingsAsync(
                    guildId,
                    savedAsRequest,
                    requireReadyForPublish: true,
                    ct);
                if (!validation.Valid)
                {
                    var reason = validation.ErrorMessage ?? "工單面板發布前驗證失敗，請檢查欄位與 Bot 權限。";
                    try
                    {
                        await stateStore.RecordValidationFailureAsync(
                            guildId,
                            access.GuildName,
                            $"[工單中心] 發布驗證失敗：{reason}",
                            ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        LogRedactedPersistenceFailure(
                            loggerFactory.CreateLogger("SuDoBot.Web.TicketsApi"),
                            ex,
                            operation: "RecordTicketPublishValidationFailure",
                            guildId: guildId,
                            traceId: httpContext.TraceIdentifier,
                            discordOptions.Value,
                            supabaseOptions.Value,
                            portalOptions.Value);
                    }

                    return Results.Json(new { error = reason }, statusCode: StatusCodes.Status400BadRequest);
                }

                try
                {
                    var liveResources = await permissionService.TryGetLiveGuildTicketResourcesAsync(guildId, ct);
                    var updated = await stateStore.RequestTicketPanelPublishAsync(
                        guildId,
                        access.GuildName,
                        userCtx.UserId,
                        liveResources,
                        ct);
                    return Results.Ok(updated);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    LogRedactedPersistenceFailure(
                        loggerFactory.CreateLogger("SuDoBot.Web.TicketsApi"),
                        ex,
                        operation: "POST /api/guilds/{guildId}/tickets/publish",
                        guildId: guildId,
                        traceId: httpContext.TraceIdentifier,
                        discordOptions.Value,
                        supabaseOptions.Value,
                        portalOptions.Value);

                    return Results.Json(
                        new
                        {
                            error = "暫時無法送出面板發布請求，請稍後再試。",
                            traceId = httpContext.TraceIdentifier
                        },
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }
            });

            // --- Internal Bot Sync APIs (Shared Secret Protected) ---
            app.MapPost("/internal/bot/sync", async (
                BotSyncRequest request,
                HttpContext httpContext,
                IOptions<DiscordOptions> discordOptions,
                IOptions<SupabaseOptions> supabaseOptions,
                IOptions<PortalRuntimeOptions> portalOptions,
                PortalStateStore stateStore,
                ILoggerFactory loggerFactory,
                CancellationToken ct) =>
            {
                if (!VerifyBotSharedSecret(httpContext, portalOptions.Value.SharedSecret))
                {
                    return Results.Json(new { error = "Unauthorized bot request" }, statusCode: StatusCodes.Status401Unauthorized);
                }

                try
                {
                    var response = await stateStore.ProcessBotSyncAsync(request, ct);
                    return Results.Ok(response);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    LogRedactedPersistenceFailure(
                        loggerFactory.CreateLogger("SuDoBot.Web.BotSyncApi"),
                        ex,
                        operation: "POST /internal/bot/sync",
                        guildId: "-",
                        traceId: httpContext.TraceIdentifier,
                        discordOptions.Value,
                        supabaseOptions.Value,
                        portalOptions.Value);

                    return Results.Json(
                        new { error = "Persistence backend unavailable", traceId = httpContext.TraceIdentifier },
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }
            });

            app.MapPost("/internal/bot/ack", async (
                BotAckRequest request,
                HttpContext httpContext,
                IOptions<DiscordOptions> discordOptions,
                IOptions<SupabaseOptions> supabaseOptions,
                IOptions<PortalRuntimeOptions> portalOptions,
                PortalStateStore stateStore,
                ILoggerFactory loggerFactory,
                CancellationToken ct) =>
            {
                if (!VerifyBotSharedSecret(httpContext, portalOptions.Value.SharedSecret))
                {
                    return Results.Json(new { error = "Unauthorized bot request" }, statusCode: StatusCodes.Status401Unauthorized);
                }

                if (string.IsNullOrWhiteSpace(request.GuildId) || request.Version <= 0)
                {
                    return Results.BadRequest(new { error = "Invalid guildId or version" });
                }

                try
                {
                    var updated = await stateStore.ProcessBotAckAsync(request, ct);
                    return Results.Ok(new { updated });
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    LogRedactedPersistenceFailure(
                        loggerFactory.CreateLogger("SuDoBot.Web.BotSyncApi"),
                        ex,
                        operation: "POST /internal/bot/ack",
                        guildId: request.GuildId,
                        traceId: httpContext.TraceIdentifier,
                        discordOptions.Value,
                        supabaseOptions.Value,
                        portalOptions.Value);

                    return Results.Json(
                        new { error = "Persistence backend unavailable", traceId = httpContext.TraceIdentifier },
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }
            });
        }

        private static string[] BuildAvailableModes(bool isOwner, bool canManageServers)
        {
            var list = new List<string>(2);
            if (canManageServers) list.Add("server");
            if (isOwner) list.Add("owner");
            return list.ToArray();
        }

        private static async Task<UserAuthContext> ExtractUserContextAsync(HttpContext httpContext)
        {
            var principal = httpContext.User;
            if (principal.Identity?.IsAuthenticated != true)
            {
                return new UserAuthContext(false, string.Empty, string.Empty, null);
            }

            var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
            var globalName = principal.FindFirstValue("urn:discord:global_name");
            var username = !string.IsNullOrWhiteSpace(globalName)
                ? globalName!
                : (principal.FindFirstValue(ClaimTypes.Name) ?? userId);

            var accessToken = await httpContext.GetTokenAsync("access_token");
            return new UserAuthContext(
                !string.IsNullOrWhiteSpace(userId),
                userId,
                username,
                accessToken);
        }

        private static bool VerifyBotSharedSecret(HttpContext httpContext, string configuredSecret)
        {
            if (string.IsNullOrWhiteSpace(configuredSecret))
            {
                return false;
            }

            if (!httpContext.Request.Headers.TryGetValue(BotSecretHeaderName, out var providedValues))
            {
                return false;
            }

            var provided = providedValues.ToString();
            if (string.IsNullOrEmpty(provided))
            {
                return false;
            }

            var expectedBytes = Encoding.UTF8.GetBytes(configuredSecret.Trim());
            var providedBytes = Encoding.UTF8.GetBytes(provided.Trim());
            return CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
        }

        private static void LogRedactedPersistenceFailure(
            ILogger logger,
            Exception ex,
            string operation,
            string guildId,
            string traceId,
            DiscordOptions discordOptions,
            SupabaseOptions supabaseOptions,
            PortalRuntimeOptions portalOptions)
        {
            string?[] secrets =
            [
                supabaseOptions.ServiceRoleKey,
                discordOptions.BotToken,
                discordOptions.ClientSecret,
                portalOptions.SharedSecret
            ];

            if (ex is SupabaseUpstreamException upstream)
            {
                logger.LogError(
                    "Persistence dependency failure in {Operation} (GuildId={GuildId}, TraceId={TraceId}, UpstreamMethod={UpstreamMethod}, UpstreamPath={UpstreamPath}, UpstreamStatus={UpstreamStatus}, UpstreamCode={UpstreamCode}): {Summary}",
                    operation,
                    guildId,
                    traceId,
                    upstream.HttpMethodName,
                    upstream.EndpointPath,
                    upstream.UpstreamStatusCode,
                    upstream.UpstreamErrorCode ?? "-",
                    DiagnosticRedactor.Sanitize(upstream.RedactedSummary, secrets));
                return;
            }

            logger.LogError(
                "Persistence error in {Operation} (GuildId={GuildId}, TraceId={TraceId}, ExceptionType={ExceptionType}): {RedactedMessage}",
                operation,
                guildId,
                traceId,
                ex.GetType().Name,
                DiagnosticRedactor.Sanitize(ex.Message, secrets));
        }
    }
}

public partial class Program;
