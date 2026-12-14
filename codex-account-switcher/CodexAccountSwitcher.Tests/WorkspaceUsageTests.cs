using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using CodexAccountSwitcher.Core;
using CodexAccountSwitcher.DesktopBridge;

namespace CodexAccountSwitcher.Tests;

public sealed class WorkspaceUsageTests
{
    private const string Check = "/backend-api/wham/accounts/check";
    private const string Legacy = "/backend-api/accounts/check/v4-2023-04-27";
    private const string Usage = "/backend-api/wham/usage";
    private static readonly byte[] Login = """{"tokens":{"access_token":"fixture-only","account_id":"account-A"}}"""u8.ToArray();

    private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(content, Encoding.UTF8, "application/json")
    };

    private sealed class Handler(Func<string, string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        internal ConcurrentBag<(string Path, string Id, string? Route)> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://chatgpt.com", request.RequestUri!.GetLeftPart(UriPartial.Authority));
            Assert.Equal("Bearer fixture-only", request.Headers.Authorization?.ToString());
            var id = request.Headers.GetValues("ChatGPT-Account-Id").Single();
            var uri = request.RequestUri.AbsolutePath;
            var route = request.Headers.TryGetValues("X-OpenAI-Account-Routing-Override", out var routes)
                ? routes.Single() : null;
            Requests.Add((uri, id, route));
            return Task.FromResult(respond(uri, id));
        }
    }

    [Fact]
    public async Task QueriesEachAccessibleWorkspaceAndKeepsErrorsLocal()
    {
        var handler = new Handler((path, id) => path switch
        {
            Check => Json("""
            {"accounts":[
                {"id":"account-B","name":"Research","plan_type":"team","account_routing_override":"us","can_access_with_session":true},
                {"id":"account-A","structure":"personal","plan_type":"plus","workspace_backend_origin":"NO_CONSTRAINT",
                    "account_routing_override":"NO_CONSTRAINT","can_access_with_session":true},
                {"id":"account-C","name":"SSO only","can_access_with_session":false},
                {"id":"account-D","is_deactivated":true},
                {"id":"account-E","workspace_backend_origin":"https://invalid.example"},
                {"id":"account-F","is_fedramp_compliant_workspace":true},
                {"id":"account-G","account_routing_override":"unknown"},
                {"id":"account-H","name":"Expired"},
                {"id":"account-I","name":"Bad response"}
            ]}
            """),
            Usage when id == "account-A" => Json("""
              {"plan_type":"plus","account_id":"account-A","rate_limit":{"primary_window":{"used_percent":12.5,"limit_window_seconds":18000,"reset_at":1900000000},
                "secondary_window":{"used_percent":100,"limit_window_seconds":604800,"reset_at":1900100000}}}
              """),
            Usage when id == "account-B" => Json("""
              {"account_id":"account-B","plan_type":"team","rate_limit":{"primary_window":{"used_percent":26,"limit_window_seconds":2592000,"reset_at":1900000000}},
               "rate_limit_reset_credits":{"available_count":2}}
              """),
            Usage when id == "account-H" => new(HttpStatusCode.Forbidden),
            Usage when id == "account-I" => Json("not-json"),
            _ => throw new Exception("Unexpected request")
        });
        using var client = new HttpClient(handler);
        var report = await new CodexUsageService(client).FetchWorkspacesAsync(Login, default);
        Assert.False(report.Incomplete);
        var rows = report.Workspaces;
        Assert.Equal(9, rows.Length);
        Assert.True(rows[0].Selected && rows[0].Personal);
        Assert.Equal(87.5, rows[0].FiveHour?.PercentLeft);
        Assert.Equal(0, rows[0].Weekly?.PercentLeft);
        Assert.Equal(1900100000, rows[0].Weekly?.ResetAt?.ToUnixTimeSeconds());
        Assert.Equal("Research", rows[1].Name);
        Assert.Equal("Business", rows[1].PlanName);
        Assert.Equal(74, rows[1].Monthly?.PercentLeft);
        Assert.Equal(2, rows[1].ResetCredits);
        Assert.Equal(new[] { "ok", "ok", "signIn", "inactive", "separate", "separate", "separate", "signIn", "unavailable" },
            rows.Select(r => r.Status));
        Assert.Equal(5, handler.Requests.Count);
        Assert.Contains((Check, "account-A", null), handler.Requests);
        Assert.Contains((Usage, "account-B", "us"), handler.Requests);
        var rendered = JsonSerializer.Serialize(report);
        Assert.DoesNotContain("account-", rendered);
        Assert.DoesNotContain("fixture-only", rendered);
        Assert.DoesNotContain("invalid.example", rendered);
    }

    [Fact]
    public async Task SavedLoginMustMatchBothTheWorkspaceAndTheSameUser()
    {
        var primary = FixtureLogin("account-A", "user-A");
        var otherLogin = FixtureLogin("account-B", "user-A");
        var wrongOwner = FixtureLogin("account-C", "user-B");
        var unlisted = FixtureLogin("unlisted", "user-A");
        var sessions = new Dictionary<string, byte[]>
        {
            ["account-B"] = otherLogin.Bytes, ["account-C"] = wrongOwner.Bytes,
            ["account-D"] = otherLogin.Bytes, ["unlisted"] = unlisted.Bytes
        };
        var handler = new SavedHandler(primary.Access, otherLogin.Access);
        using var client = new HttpClient(handler);
        var report = await new CodexUsageService(client).FetchWorkspacesAsync(primary.Bytes, default, sessions);
        Assert.Equal(3, handler.Calls);
        Assert.Equal(new[] { "ok", "ok", "signIn", "signIn" }, report.Workspaces.Select(w => w.Status));
        Assert.Equal(75, report.Workspaces[0].Weekly?.PercentLeft);
        Assert.Equal(32, report.Workspaces[1].Weekly?.PercentLeft);
        Assert.DoesNotContain("user-A", JsonSerializer.Serialize(report));
    }

    private static (byte[] Bytes, string Access) FixtureLogin(string account, string user)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> {
            ["https://api.openai.com/auth"] = new { chatgpt_user_id = user, chatgpt_account_id = account }
        });
        var access = "fixture." + Convert.ToBase64String(body).TrimEnd('=').Replace('+', '-').Replace('/', '_') + ".fixture";
        return (JsonSerializer.SerializeToUtf8Bytes(new { tokens = new { account_id = account, access_token = access } }), access);
    }

    private sealed class SavedHandler(string primary, string secondary) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            var id = request.Headers.GetValues("ChatGPT-Account-Id").Single();
            Assert.True(id is "account-A" or "account-B");
            Assert.Equal(id == "account-A" ? primary : secondary, request.Headers.Authorization?.Parameter);
            Assert.Equal(HttpMethod.Get, request.Method);
            if (request.RequestUri!.AbsolutePath == Check) return Task.FromResult(Json("""
                {"accounts":[{"id":"account-A"},{"id":"account-B","can_access_with_session":false},
                  {"id":"account-C","can_access_with_session":false},{"id":"account-D","can_access_with_session":false}]}
                """));
            return Task.FromResult(Json(JsonSerializer.Serialize(new {
                plan_type = "plus", weekly = new { percent_left = id == "account-A" ? 75 : 32 }
            })));
        }
    }

    [Fact]
    public async Task LegacyMapIgnoresDefaultAliasAndIncludesUnorderedMembers()
    {
        var handler = new Handler((path, id) => path switch
        {
            Check => new(HttpStatusCode.NotFound),
            Legacy => Json("""
                {"accounts":{
                  "default":{"account":{"account_id":"account-A","name":"Alias"}},
                  "account-X":{"account":{"account_id":"account-X","name":"Other"}},
                  "account-A":{"account":{"account_id":"account-A","name":"Home"}},
                  "account-Y":{"account":{"account_id":"account-Y","name":"Agency"},"can_access_with_session":false},
                  "account-Z":{"account":{"account_id":"account-Z","name":"Team"}}
                },"account_ordering":["account-Z","account-A","account-Y"]}
                """),
            Usage => Json(JsonSerializer.Serialize(new { account_id = id, plan_type = "free", rate_limit = (object?)null })),
            _ => throw new Exception()
        });
        using var client = new HttpClient(handler);
        var report = await new CodexUsageService(client).FetchWorkspacesAsync(Login, default);
        Assert.Equal(new[] { "Home", "Team", "Agency", "Other" }, report.Workspaces.Select(r => r.Name));
        Assert.Equal(3, handler.Requests.Count(x => x.Path == Usage));
        Assert.Equal("signIn", report.Workspaces[2].Status);
        Assert.Equal("ok", report.Workspaces[3].Status);
        Assert.Equal("Free", report.Workspaces[3].PlanName);
    }

    [Fact]
    public async Task NeverAssignsCurrentQuotaToAnUnrelatedWorkspaceOrConflictingMembership()
    {
        var handler = new Handler((path, id) => path == Check ? Json("""
            {"accounts":[{"id":"account-A"},{"id":"account-B"},{"id":"account-C","plan_type":"team"},
            {"id":"conflict"},{"id":"conflict","can_access_with_session":false},{"id":"malformed\r\nheader"}]}
            """) : id == "account-C" ? Json("""{"plan_type":"plus"}""") :
            Json("""{"account_id":"account-A","plan_type":"plus","primary_window":{"used_percent":20,"limit_window_seconds":18000}}"""));
        using var client = new HttpClient(handler);
        var result = await new CodexUsageService(client).FetchWorkspacesAsync(Login, default);
        Assert.True(result.Incomplete);
        Assert.Equal(4, result.Workspaces.Length);
        Assert.Equal(80, result.Workspaces[0].FiveHour?.PercentLeft);
        Assert.All(result.Workspaces.Skip(1), item =>
        {
            Assert.Equal("mismatch", item.Status);
            Assert.Null(item.FiveHour);
        });
        Assert.Equal(4, handler.Requests.Count);
    }

    [Theory]
    [InlineData(401, "workspaces.signIn")]
    [InlineData(403, "workspaces.signIn")]
    [InlineData(429, "workspaces.limited")]
    [InlineData(500, "workspaces.unavailable")]
    [InlineData(302, "workspaces.unavailable")]
    public async Task DiscoveryErrorsAreNotRetriedOrRedirected(int code, string expected)
    {
        var handler = new Handler((_, _) => new((HttpStatusCode)code));
        using var client = new HttpClient(handler);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new CodexUsageService(client).FetchWorkspacesAsync(Login, default));
        Assert.Equal(expected, error.Message);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("active")]
    [InlineData("saved")]
    [InlineData("changed")]
    [InlineData("logout")]
    [InlineData("unknown")]
    [InlineData("remote")]
    public async Task DesktopLookupIsReadOnlyAndBoundToTheSelectedLogin(string scenario)
    {
        var temp = Directory.CreateTempSubdirectory("workspace-usage-");
        try
        {
            var home = Path.Combine(temp.FullName, ".codex");
            var layout = CodexHomeLayout.FromHome(home);
            Directory.CreateDirectory(layout.ProfilesDirectory);
            var db = new SqliteAppDatabase(Path.Combine(temp.FullName, "nxt.db"));
            db.SetSelectedCodexHome(home);
            var files = new RealFileSystem();
            var service = new AccountSwitcherService(layout, files, new NoProcesses(), db);
            File.WriteAllBytes(layout.AuthJsonPath, Login);
            var active = service.CreateProfileFromCurrentLogin("First", null);
            Assert.True(active.Success);
            var target = active.ActiveProfile!;
            if (scenario == "saved")
            {
                target = service.AddProfile("Second").Name;
                File.WriteAllBytes(layout.ProfileAuthPath(target), Login);
                File.WriteAllText(layout.AuthJsonPath, """{"tokens":{"access_token":"other","account_id":"account-Q"}}""");
            }
            if (scenario == "logout") File.Delete(layout.AuthJsonPath);
            if (scenario == "unknown") target = "unknown";
            var marker = File.ReadAllBytes(layout.ActiveProfilePath);
            var auth = File.Exists(layout.AuthJsonPath) ? File.ReadAllBytes(layout.AuthJsonPath) : null;
            var preserved = CodexUsageResult.Succeeded(null, null, DateTimeOffset.UtcNow) with { PlanName = "Plus" };
            db.SaveLimits(home, target, "existing-fixture-version", preserved);
            var handler = new Handler((path, id) =>
            {
                if (scenario == "changed") File.WriteAllText(layout.AuthJsonPath, "{}");
                return path == Check ? Json("""{"accounts":[{"id":"account-A"}]}""") : Json("""{"plan_type":"free"}""");
            });
            var server = new DesktopBridgeServer(db, files, new NoProcesses(), () => new HttpClient(handler, false));
            var request = new DesktopBridgeRequest("fixture", "getWorkspaceLimits",
                JsonSerializer.SerializeToElement(new { name = target, accountId = "arbitrary", url = "https://invalid.example" }));
            var result = await server.HandleCommandAsync(request, default, scenario == "remote" ? () => true : null);
            Assert.Equal(scenario is "active" or "saved", result.Ok);
            Assert.Equal(scenario is "active" or "saved" or "changed" ? 2 : 0, handler.Requests.Count);
            if (scenario == "changed") Assert.Equal("workspaces.changed", result.Error);
            else if (auth is not null) Assert.Equal(auth, File.ReadAllBytes(layout.AuthJsonPath));
            else Assert.False(File.Exists(layout.AuthJsonPath));
            if (scenario == "saved") Assert.True(File.Exists(layout.ProfileAuthPath(target)));
            Assert.Equal(marker, File.ReadAllBytes(layout.ActiveProfilePath));
            Assert.Equal("Plus", db.ReadLimits(home)[target].PlanName);
            Assert.Empty(service.ListAuthBackups());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            temp.Delete(true);
        }
    }

    private sealed class ExchangeHandler(string mode, string primary, string secondary) : HttpMessageHandler
    {
        internal readonly List<string> Selections = [];
        internal int TargetReads, Discoveries;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("https://chatgpt.com", request.RequestUri!.GetLeftPart(UriPartial.Authority));
            var access = request.Headers.Authorization!.Parameter;
            if (request.Method == HttpMethod.Get)
            {
                if (request.RequestUri.AbsolutePath == Check)
                {
                    Assert.Equal(primary, access);
                    var allowed = ++Discoveries < 2 || mode != "revoked";
                    return Json(JsonSerializer.Serialize(new { accounts = new object[] {
                        new { id = "account-A", can_access_with_session = true },
                        new { id = "account-B", can_access_with_session = allowed },
                        new { id = "account-C", can_access_with_session = false },
                        new { id = "account-D" }
                    }}));
                }
                Assert.Equal(Usage, request.RequestUri.AbsolutePath);
                if (access == primary)
                    return Json("""{"account_id":"account-A","plan_type":"plus","weekly":{"percent_left":67}}""");
                Assert.Equal(secondary, access);
                Assert.Equal("account-B", request.Headers.GetValues("ChatGPT-Account-Id").Single());
                TargetReads++;
                if (mode == "timeout") throw new OperationCanceledException();
                if (mode == "badQuota") return Json("[");
                return Json("""{"account_id":"account-B","plan_type":"team","weekly":{"percent_left":19}}""");
            }
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/backend-api/accounts/switch-workspace-token", request.RequestUri.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            var target = body.RootElement.GetProperty("workspace_id").GetString()!;
            Selections.Add(target);
            Assert.False(request.Headers.Contains("ChatGPT-Account-Id"));
            if (target == "account-B")
            {
                Assert.Equal(primary, access);
                if (mode == "denied") return new(HttpStatusCode.Forbidden);
                if (mode == "transport") throw new HttpRequestException();
                var supplied = mode == "wrongUser" ? FixtureLogin("account-B", "user-X").Access : secondary;
                return Json(JsonSerializer.Serialize(new { access_token = supplied }));
            }
            Assert.Equal("account-A", target);
            Assert.Equal(mode is "wrongUser" or "transport" ? primary : secondary, access);
            if (mode == "restore") return new(HttpStatusCode.ServiceUnavailable);
            return Json(JsonSerializer.Serialize(new { access_token = mode == "wrongReturn" ? secondary : primary }));
        }
    }

    [Theory]
    [InlineData("success")]
    [InlineData("revoked")]
    [InlineData("timeout")]
    [InlineData("denied")]
    [InlineData("wrongUser")]
    [InlineData("wrongReturn")]
    [InlineData("badQuota")]
    [InlineData("transport")]
    [InlineData("restore")]
    [InlineData("changed")]
    public async Task TemporaryLookupRequiresOneTimeConfirmationAndRestoresSelection(string mode)
    {
        var temp = Directory.CreateTempSubdirectory("workspace-lookup-");
        try
        {
            var home = Path.Combine(temp.FullName, ".codex");
            var layout = CodexHomeLayout.FromHome(home);
            Directory.CreateDirectory(layout.ProfilesDirectory);
            var db = new SqliteAppDatabase(Path.Combine(temp.FullName, "nxt.db"));
            db.SetSelectedCodexHome(home);
            var files = new RealFileSystem();
            var service = new AccountSwitcherService(layout, files, new NoProcesses(), db);
            var primary = FixtureLogin("account-A", "user-A");
            var secondary = FixtureLogin("account-B", "user-A");
            File.WriteAllBytes(layout.AuthJsonPath, primary.Bytes);
            var name = service.CreateProfileFromCurrentLogin("First", null).ActiveProfile!;
            var handler = new ExchangeHandler(mode, primary.Access, secondary.Access);
            var server = new DesktopBridgeServer(db, files, new NoProcesses(), () => new HttpClient(handler, false));
            var report = Assert.IsType<WorkspaceReport>((await server.HandleCommandAsync(new("1", "getWorkspaceLimits",
                JsonSerializer.SerializeToElement(new { name })), default)).Data);
            var ticket = Assert.Single(report.Workspaces, row => row.LookupTicket != null).LookupTicket!;
            Assert.Equal("mismatch", report.Workspaces[1].Status);
            Assert.NotNull(report.Workspaces[1].LookupTicket);
            Assert.DoesNotContain("account-B", JsonSerializer.Serialize(report));
            Task<DesktopBridgeResponse> Query(string key, bool confirmed, bool remote = false) =>
                server.HandleCommandAsync(new("2", "queryWorkspaceTemporarily", JsonSerializer.SerializeToElement(
                    new { name, confirmed, ticket = key, workspace_id = "account-C" })), default, remote ? () => true : null);
            Assert.False((await Query(ticket, false)).Ok);
            Assert.False((await Query(ticket, true, true)).Ok);
            Assert.False((await Query("arbitrary", true)).Ok);
            Assert.Empty(handler.Selections);

            if (mode == "changed") File.WriteAllBytes(layout.AuthJsonPath, secondary.Bytes);
            var result = await Query(ticket, true);
            if (mode is "changed" or "revoked") Assert.Equal("workspaces.changed", result.Error);
            else if (mode is "restore" or "wrongReturn") Assert.Equal("workspaces.restoreFailed", result.Error);
            else
            {
                var item = Assert.IsType<WorkspaceQuota>(result.Data);
                Assert.Equal(mode == "success" ? "ok" : mode == "denied" ? "signIn" : "unavailable", item.Status);
                if (mode == "success") Assert.Equal(19, item.Weekly?.PercentLeft);
                else Assert.Null(item.Weekly);
            }
            Assert.False((await Query(ticket, true)).Ok);
            if (mode is "changed" or "revoked") Assert.Empty(handler.Selections);
            else if (mode == "denied") Assert.Equal(new[] { "account-B" }, handler.Selections);
            else Assert.Equal(new[] { "account-B", "account-A" }, handler.Selections);
            Assert.Equal(mode is "changed" or "revoked" or "denied" or "wrongUser" or "transport" ? 0 : 1, handler.TargetReads);
            Assert.Equal(mode == "changed" ? secondary.Bytes : primary.Bytes, File.ReadAllBytes(layout.AuthJsonPath));
            Assert.Empty(service.ListAuthBackups());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            temp.Delete(true);
        }
    }

    private sealed class NoProcesses : ICodexProcessService
    {
        public IReadOnlyList<CodexProcessInfo> FindRunningCodexProcesses() => throw new NotSupportedException();
        public Task StopCodexAsync(TimeSpan timeout, CancellationToken token) => throw new NotSupportedException();
        public Task LaunchCodexAsync(CancellationToken token) => throw new NotSupportedException();
    }
}
