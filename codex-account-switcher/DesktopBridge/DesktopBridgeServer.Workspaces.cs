using System.Security.Cryptography;
using CodexAccountSwitcher.Core;

namespace CodexAccountSwitcher.DesktopBridge;

public sealed partial class DesktopBridgeServer
{
    private sealed record WorkspaceTicket(string Profile, string Home, string LoginHash, string Target, DateTimeOffset Expires);
    // Only the latest open report is eligible. The renderer never supplies a workspace ID.
    private Dictionary<string, WorkspaceTicket> _workspaceTickets = new(StringComparer.Ordinal);

    private byte[] ReadWorkspaceLogin(CodexHomeLayout layout, AccountSwitcherService switcher, string name)
    {
        if (!string.Equals(ResolveLayout()?.CodexHome, layout.CodexHome, StringComparison.OrdinalIgnoreCase) ||
            switcher.HasPendingProfileLogin() || !_database.LoadProfiles(layout).Any(p => p.Name == name))
            throw new InvalidOperationException("workspaces.changed");
        // Never fall back to a saved snapshot after an active sign-out.
        if (switcher.ReadActiveProfile() == name)
        {
            if (!_fileSystem.FileExists(layout.AuthJsonPath)) throw new InvalidOperationException("workspaces.signIn");
            return _fileSystem.ReadAllBytes(layout.AuthJsonPath);
        }
        var credentials = new ProfileCredentialStore(layout, _fileSystem);
        if (!credentials.HasCredentials(name)) throw new InvalidOperationException("workspaces.signIn");
        return credentials.ReadSnapshot(name);
    }

    private async Task<WorkspaceReport> ReadWorkspaceLimitsAsync(CodexHomeLayout layout, AccountSwitcherService switcher,
        string name, CancellationToken token)
    {
        byte[]? login = null;
        byte[]? current = null;
        var saved = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        try
        {
            // Do not hold the account gate over the network. Discard results if
            // the profile, home or signed-in account changed during the lookup.
            await using (await ApplicationOperationGate.AcquireAsync(_database, token))
            {
                login = ReadWorkspaceLogin(layout, switcher, name);
                var binding = CodexUsageService.WorkspaceBinding(login);
                if (binding.Subject != null)
                {
                    var credentials = new ProfileCredentialStore(layout, _fileSystem);
                    var active = switcher.ReadActiveProfile();
                    foreach (var profile in _database.LoadProfiles(layout))
                    {
                        if (profile.Name == name) continue;
                        byte[]? other = null;
                        try
                        {
                            other = active == profile.Name ? _fileSystem.ReadAllBytes(layout.AuthJsonPath)
                                : credentials.ReadSnapshot(profile.Name);
                            var key = CodexUsageService.WorkspaceBinding(other);
                            if (key.Subject == binding.Subject && key.Workspace is not null &&
                                key.Workspace != binding.Workspace && saved.TryAdd(key.Workspace, other)) other = null;
                        }
                        catch (Exception ex) when (ex is IOException or InvalidDataException or CryptographicException
                            or UnauthorizedAccessException) { /* Unavailable saved login. */ }
                        finally { if (other != null) CryptographicOperations.ZeroMemory(other); }
                    }
                }
            }
            using var http = _httpClientFactory();
            var tickets = new Dictionary<string, WorkspaceTicket>(StringComparer.Ordinal);
            string Issue(string target)
            {
                var id = Guid.NewGuid().ToString("N");
                tickets.Add(id, new(name, layout.CodexHome, Convert.ToHexString(SHA256.HashData(login)), target,
                    DateTimeOffset.UtcNow.AddMinutes(5)));
                return id;
            }
            var result = await new CodexUsageService(http).FetchWorkspacesAsync(login, token, saved, Issue);
            await using (await ApplicationOperationGate.AcquireAsync(_database, token))
            {
                current = ReadWorkspaceLogin(layout, switcher, name);
                if (!CryptographicOperations.FixedTimeEquals(login, current))
                    throw new InvalidOperationException("workspaces.changed");
                _workspaceTickets = tickets;
            }
            return result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (InvalidOperationException ex) when (ex.Message is "workspaces.changed" or "workspaces.signIn"
            or "workspaces.limited" or "workspaces.unavailable") { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new InvalidOperationException("workspaces.unavailable");
        }
        finally
        {
            if (login != null) CryptographicOperations.ZeroMemory(login);
            foreach (var other in saved.Values) CryptographicOperations.ZeroMemory(other);
            if (current != null) CryptographicOperations.ZeroMemory(current);
        }
    }

    private async Task<WorkspaceQuota> TemporaryWorkspaceLookupAsync(CodexHomeLayout layout,
        AccountSwitcherService switcher, string name, string ticket, bool confirmed, CancellationToken token)
    {
        byte[]? login = null;
        byte[]? current = null;
        try
        {
            using var admission = CancellationTokenSource.CreateLinkedTokenSource(token);
            admission.CancelAfter(TimeSpan.FromSeconds(10));
            await using var gate = await ApplicationOperationGate.AcquireAsync(_database, admission.Token);
            if (!confirmed || !_workspaceTickets.Remove(ticket, out var pending) ||
                pending.Profile != name || pending.Home != layout.CodexHome || pending.Expires <= DateTimeOffset.UtcNow)
                throw new InvalidOperationException("workspaces.changed");
            login = ReadWorkspaceLogin(layout, switcher, name);
            if (pending.LoginHash != Convert.ToHexString(SHA256.HashData(login)))
                throw new InvalidOperationException("workspaces.changed");
            using var http = _httpClientFactory();
            var result = await new CodexUsageService(http).QueryTemporarilyAsync(login, pending.Target, token);
            current = ReadWorkspaceLogin(layout, switcher, name);
            if (!CryptographicOperations.FixedTimeEquals(login, current))
                throw new InvalidOperationException("workspaces.changed");
            return result;
        }
        catch (InvalidOperationException ex) when (ex.Message == "workspaces.restoreFailed")
        {
            _workspaceTickets.Clear();
            throw;
        }
        catch (InvalidOperationException ex) when (ex.Message is "workspaces.changed" or "workspaces.signIn"
            or "workspaces.limited" or "workspaces.unavailable") { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new InvalidOperationException("workspaces.unavailable");
        }
        finally
        {
            if (login != null) CryptographicOperations.ZeroMemory(login);
            if (current != null) CryptographicOperations.ZeroMemory(current);
        }
    }
}
