using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace CodexAccountSwitcher.Core;

// Only presentation fields cross the desktop bridge. Membership IDs, credentials,
// authentication headers and raw service errors stay out of the renderer.
internal sealed record WorkspaceQuota(string? Name, bool Personal, bool Selected, string? PlanName,
    string Status, CodexUsageWindow? FiveHour = null, CodexUsageWindow? Weekly = null,
    CodexUsageWindow? Monthly = null, bool HasUnrecognizedWindows = false, int? ResetCredits = null,
    string? LookupTicket = null);
internal sealed record WorkspaceReport(WorkspaceQuota[] Workspaces, bool Incomplete, DateTimeOffset FetchedAt);

public sealed partial class CodexUsageService
{
    private static readonly Uri WorkspaceEndpoint = new("https://chatgpt.com/backend-api/wham/accounts/check");
    private static readonly Uri LegacyWorkspaceEndpoint = new("https://chatgpt.com/backend-api/accounts/check/v4-2023-04-27");
    private sealed record Membership(string Id, string? Routing, WorkspaceQuota Summary, bool CanSwitch);

    private async Task<(Membership[] Entries, bool Incomplete)> DiscoverAsync(AuthReadResult auth, CancellationToken token)
    {
        var response = await SendWorkspaceGet(WorkspaceEndpoint, auth, null, token);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            response.Dispose();
            response = await SendWorkspaceGet(LegacyWorkspaceEndpoint, auth, null, token);
        }
        using (response)
        {
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException("workspaces." + ResponseStatus(response.StatusCode));
            using var inventory = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token),
                cancellationToken: token);
            return ParseMemberships(inventory.RootElement, auth.AccountId);
        }
    }

    // This is an on-demand read. No token exchange, workspace activation, quota
    // cache writes or rotation pass is involved.
    internal async Task<WorkspaceReport> FetchWorkspacesAsync(ReadOnlyMemory<byte> document, CancellationToken token,
        IReadOnlyDictionary<string, byte[]>? savedWorkspaces = null, Func<string, string>? issueTicket = null)
    {
        var auth = ReadAuth(document.Span);
        if (!auth.Success || !ValidWorkspaceId(auth.AccountId)) throw new InvalidOperationException("workspaces.signIn");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(22));
        var (entries, incomplete) = await DiscoverAsync(auth, budget.Token);

        // Preserve service order across concurrent requests. A single inaccessible
        // workspace cannot erase the others. Stop scheduling new requests on 429.
        var results = entries.Select(x => x.Summary).ToArray();
        var subject = WorkspaceSubject(auth.AccessToken, auth.AccountId);
        var limited = 0;
        await Parallel.ForEachAsync(Enumerable.Range(0, entries.Length),
            new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = token }, async (index, _) =>
        {
            var entry = entries[index];
            if (entry.Summary.Status is not ("pending" or "signIn")) return;
            var bound = auth;
            // Select only separately saved sessions for this same user and a
            // workspace listed by their membership response. No email matching.
            if (!entry.Summary.Selected && subject is not null && savedWorkspaces != null &&
                savedWorkspaces.TryGetValue(entry.Id, out var saved))
            {
                var candidate = ReadAuth(saved);
                if (candidate.Success && candidate.AccountId == entry.Id &&
                    WorkspaceSubject(candidate.AccessToken, entry.Id) == subject)
                    bound = candidate;
            }
            if (entry.Summary.Status == "signIn" && bound == auth) return;
            if (Volatile.Read(ref limited) != 0 || budget.IsCancellationRequested)
            {
                results[index] = entry.Summary with { Status = budget.IsCancellationRequested ? "unavailable" : "limited" };
                return;
            }
            try
            {
                results[index] = await QueryWorkspaceAsync(bound, entry, budget.Token);
                if (results[index].Status == "limited") Interlocked.Exchange(ref limited, 1);
            }
            catch (Exception ex) when (ex is IOException or JsonException or HttpRequestException or
                InvalidOperationException or FormatException || ex is OperationCanceledException && !token.IsCancellationRequested)
            {
                results[index] = entry.Summary with { Status = "unavailable" };
            }
        });
        token.ThrowIfCancellationRequested();
        if (issueTicket != null && subject != null && limited == 0 && !incomplete &&
            entries[0].Summary.Selected && entries[0].Summary.Status == "pending" && results[0].Status == "ok")
        {
            for (int i = 1; i < entries.Length; i++)
                if (entries[i].CanSwitch && results[i].Status is "mismatch" or "signIn")
                    results[i] = results[i] with { LookupTicket = issueTicket(entries[i].Id) };
        }
        return new(results, incomplete, DateTimeOffset.UtcNow);
    }

    internal static (string? Subject, string? Workspace) WorkspaceBinding(byte[] login)
    {
        var auth = ReadAuth(login);
        if (!auth.Success) return default;
        return (WorkspaceSubject(auth.AccessToken, auth.AccountId), auth.AccountId);
    }

    // A retained ID token can refer to an earlier workspace. Use the access
    // token's workspace and user pair only for matching existing local sessions.
    private static string? WorkspaceSubject(string access, string expectedId)
    {
        var parts = access.Split('.', 4);
        if (parts.Length != 3) return null;
        byte[]? payload = null;
        try
        {
            var raw = parts[1].Replace('-', '+').Replace('_', '/');
            payload = Convert.FromBase64String(raw.PadRight((raw.Length + 3) / 4 * 4, '='));
            using var jwt = JsonDocument.Parse(payload);
            if (jwt.RootElement.ValueKind != JsonValueKind.Object ||
                !jwt.RootElement.TryGetProperty("https://api.openai.com/auth", out var claims) ||
                GetString(claims, "chatgpt_account_id") != expectedId) return null;
            var user = GetString(claims, "chatgpt_user_id") ?? GetString(claims, "user_id");
            return string.IsNullOrWhiteSpace(user) ? null :
                Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(user)));
        }
        catch (Exception ex) when (ex is JsonException or FormatException) { return null; }
        finally { if (payload != null) CryptographicOperations.ZeroMemory(payload); }
    }

    private async Task<HttpResponseMessage> SendWorkspaceGet(Uri endpoint, AuthReadResult auth, string? routing,
        CancellationToken token)
    {
        // Never use an origin, endpoint or URL supplied by membership metadata.
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        request.Headers.Add("ChatGPT-Account-Id", auth.AccountId);
        if (routing is "us" or "us_cr") request.Headers.Add("X-OpenAI-Account-Routing-Override", routing);
        request.Headers.UserAgent.ParseAdd("CodexAccountSwitcher/" + typeof(CodexUsageService).Assembly.GetName().Version!.ToString(2));
        return await _httpClient.SendAsync(request, token);
    }

    private async Task<WorkspaceQuota> QueryWorkspaceAsync(AuthReadResult login, Membership entry, CancellationToken token)
    {
        using var response = await SendWorkspaceGet(UsageEndpoint, login with { AccountId = entry.Id }, entry.Routing, token);
        if (!response.IsSuccessStatusCode) return entry.Summary with { Status = ResponseStatus(response.StatusCode) };
        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return entry.Summary with { Status = "unavailable" };
        var returned = GetString(root, "account_id") ?? GetString(root, "chatgpt_account_id") ?? GetString(root, "accountId");
        var plan = ReadPlanName(GetString(root, "plan_type"));
        if (returned is not null && returned != entry.Id || returned is null && login.AccountId != entry.Id)
            return entry.Summary with { Status = "mismatch" };

        var windows = ParseUsageWindows(root, GetString(root, "plan_type") is { Length: > 0 });
        int? credits = root.TryGetProperty("rate_limit_reset_credits", out var summary) && TryCount(summary, out var count)
            ? count : null;
        var hasData = windows.FiveHour != null || windows.Monthly != null || windows.Weekly != null ||
            windows.HasUnrecognizedWindows || windows.ValidWithoutKnownWindow || credits != null;
        return entry.Summary with
        {
            PlanName = plan ?? entry.Summary.PlanName, Status = hasData ? "ok" : "unavailable",
            FiveHour = windows.FiveHour, Weekly = windows.Weekly, Monthly = windows.Monthly,
            HasUnrecognizedWindows = windows.HasUnrecognizedWindows, ResetCredits = credits
        };
    }

    private static string ResponseStatus(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "signIn",
        HttpStatusCode.TooManyRequests => "limited",
        _ => "unavailable"
    };

    private static bool ValidWorkspaceId(string? value) =>
        value is { Length: > 0 and <= 256 } && value != "default" &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static (Membership[] Items, bool Incomplete) ParseMemberships(JsonElement root, string selected)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("accounts", out var accounts))
            throw new InvalidOperationException("workspaces.unavailable");
        var byId = new Dictionary<string, Membership>(StringComparer.Ordinal);
        var partial = ReadFlag(root, "inventory_complete") == false;

        void Add(JsonElement wrapper, string? key)
        {
            if (wrapper.ValueKind != JsonValueKind.Object) { partial = true; return; }
            var info = wrapper.TryGetProperty("account", out var nested) ? nested : wrapper;
            var id = GetString(info, "account_id") ?? GetString(info, "id") ?? key;
            if (info.ValueKind != JsonValueKind.Object || !ValidWorkspaceId(id) || key != null && key != id)
            { partial = true; return; }
            if (byId.TryGetValue(id!, out var duplicate))
            {
                // Conflicting rows cannot be safely used to select a membership.
                byId[id!] = duplicate with { Summary = duplicate.Summary with { Status = "mismatch" } };
                partial = true;
                return;
            }

            var origin = GetString(info, "workspace_backend_origin");
            var route = GetString(info, "account_routing_override");
            var personal = GetString(info, "structure") is "personal" or "individual";
            var name = GetString(info, "name")?.Trim();
            var status = "pending";
            if (ReadFlag(info, "is_deactivated") == true || ReadFlag(wrapper, "is_deactivated") == true)
                status = "inactive";
            else if (ReadFlag(info, "is_fedramp_compliant_workspace") == true ||
                origin is not (null or "" or "NO_CONSTRAINT" or "https://chatgpt.com" or "https://chatgpt.com/") ||
                route is not (null or "" or "NO_CONSTRAINT" or "us" or "us_cr"))
                status = "separate";
            else if (ReadFlag(wrapper, "can_access_with_session") == false ||
                ReadFlag(info, "can_access_with_session") == false)
                status = "signIn";

            var canSwitch = status == "pending" && (ReadFlag(wrapper, "can_access_with_session") == true ||
                ReadFlag(info, "can_access_with_session") == true);
            byId.Add(id!, new(id!, route, new(string.IsNullOrEmpty(name) ? null : name,
                personal, id == selected, ReadPlanName(GetString(info, "plan_type")), status), canSwitch));
        }

        if (accounts.ValueKind == JsonValueKind.Array)
            foreach (var row in accounts.EnumerateArray()) Add(row, null);
        else if (accounts.ValueKind == JsonValueKind.Object)
        {
            foreach (var row in accounts.EnumerateObject())
                if (row.Name != "default") Add(row.Value, row.Name);
            if (accounts.TryGetProperty("default", out var alias) && alias.ValueKind == JsonValueKind.Object &&
                alias.TryGetProperty("account", out var account) && GetString(account, "account_id") is { } aliasId &&
                !byId.ContainsKey(aliasId)) Add(alias, aliasId);
        }
        if (byId.Count == 0) throw new InvalidOperationException("workspaces.unavailable");
        var ordered = new List<Membership>();
        if (byId.Remove(selected, out var current)) ordered.Add(current);
        else partial = true;
        if (root.TryGetProperty("account_ordering", out var order) && order.ValueKind == JsonValueKind.Array)
            foreach (var item in order.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && byId.Remove(item.GetString()!, out var member))
                    ordered.Add(member);
        ordered.AddRange(byId.Values);
        return (ordered.ToArray(), partial);
    }

    private static bool? ReadFlag(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value) &&
        value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;
}
