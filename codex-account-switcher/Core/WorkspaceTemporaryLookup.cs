using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace CodexAccountSwitcher.Core;

public sealed partial class CodexUsageService
{
    private static readonly Uri ExchangeEndpoint = new("https://chatgpt.com/backend-api/accounts/switch-workspace-token");

    // Only the separately confirmed, single-workspace command reaches this method.
    // The server also uses this selection on the next refresh. Never persist the
    // returned access token, and restore even if the usage read is cancelled.
    internal async Task<WorkspaceQuota> QueryTemporarilyAsync(byte[] login, string target, CancellationToken token)
    {
        var auth = ReadAuth(login);
        if (!auth.Success || !ValidWorkspaceId(auth.AccountId) || auth.AccountId == target ||
            WorkspaceSubject(auth.AccessToken, auth.AccountId) is not { } subject)
            throw new InvalidOperationException("workspaces.changed");

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(25));
        var (entries, incomplete) = await DiscoverAsync(auth, budget.Token);
        var entry = entries.FirstOrDefault(e => e.Id == target);
        if (incomplete || !entries[0].Summary.Selected || entries[0].Summary.Status != "pending" ||
            entry is not { CanSwitch: true } || entry.Summary.Status != "pending")
            throw new InvalidOperationException("workspaces.changed");

        budget.Token.ThrowIfCancellationRequested();
        var restoreFrom = auth;
        var restore = true;
        try
        {
            var (selected, rejected) = await ExchangeAsync(auth, entry.Id, subject, budget.Token);
            if (selected == null)
            {
                // Only a definite client rejection means no selection was made.
                restore = rejected == null;
                return entry.Summary with { Status = rejected ?? "unavailable" };
            }
            restoreFrom = selected;
            return await QueryWorkspaceAsync(selected, entry, budget.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException or
            InvalidOperationException or FormatException or OperationCanceledException)
        {
            return entry.Summary with { Status = "unavailable" };
        }
        finally
        {
            if (restore)
            {
                var restored = false;
                try
                {
                    using var recovery = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                    var result = await ExchangeAsync(restoreFrom, auth.AccountId, subject, recovery.Token);
                    restored = result.Login != null;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException) { /* Warn without exposing any response data. */ }
                if (!restored) throw new InvalidOperationException("workspaces.restoreFailed");
            }
        }
    }

    private async Task<(AuthReadResult? Login, string? Rejected)> ExchangeAsync(
        AuthReadResult from, string target, string subject, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, ExchangeEndpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", from.AccessToken);
        request.Headers.UserAgent.ParseAdd("CodexAccountSwitcher/" + typeof(CodexUsageService).Assembly.GetName().Version!.ToString(2));
        request.Content = JsonContent.Create(new { workspace_id = target });
        using var response = await _httpClient.SendAsync(request, token);
        if (!response.IsSuccessStatusCode)
            return (null, (int)response.StatusCode is >= 400 and < 500 ? ResponseStatus(response.StatusCode) : null);
        using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(token), cancellationToken: token);
        var access = GetString(doc.RootElement, "access_token");
        if (access == null || WorkspaceSubject(access, target) != subject) return (null, null);
        return (AuthReadResult.Succeeded(access, target), null);
    }
}
