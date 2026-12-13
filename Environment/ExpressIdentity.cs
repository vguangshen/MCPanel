using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace MCPanel;

internal static class ExpressIdentity
{
    private static string Vault(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new InvalidDataException("请重新填写本机账户密码。");
        return Path.Combine(ExpressConfiguration.Root, id + ".credential");
    }

    internal static SecurityIdentifier Sid(string account) => account == ""
        ? PanelBootServices.ServiceSid(ExpressInstaller.Name)
        : (SecurityIdentifier)new NTAccount(Environment.MachineName, account).Translate(typeof(SecurityIdentifier));

    internal static void Stage(ExpressApp app, string password)
    {
        app.CredentialId = Guid.NewGuid().ToString("N");
        var secret = Encoding.Unicode.GetBytes(password);
        try { app.Pending = ProtectedData.Protect(secret, Encoding.UTF8.GetBytes(app.Account), DataProtectionScope.CurrentUser); }
        finally { Array.Clear(secret, 0, secret.Length); }
    }

    internal static void Save(ExpressApp app, byte[]? pending)
    {
        if (app.Account == "") return;
        var path = Vault(app.CredentialId);
        if (pending == null)
        {
            if (!File.Exists(path)) throw new IOException("本机没有该运行身份的凭据，请重新输入密码。");
            return;
        }
        var entropy = Encoding.UTF8.GetBytes(app.Account);
        var secret = ProtectedData.Unprotect(pending, entropy, DataProtectionScope.CurrentUser);
        try
        {
            var data = ProtectedData.Protect(secret, entropy, DataProtectionScope.LocalMachine);
            var acl = new FileSecurity();
            acl.SetAccessRuleProtection(true, false);
            foreach (var sid in new[] { new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
                acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
            acl.AddAccessRule(new FileSystemAccessRule(Sid(""), FileSystemRights.Read, AccessControlType.Allow));
            using var file = new FileStream(path, FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, acl);
            file.Write(data, 0, data.Length);
        }
        finally { Array.Clear(secret, 0, secret.Length); }
    }

    private sealed record Grant(string Folder, string Sid, FileSystemRights Rights)
    {
        internal FileSystemAccessRule Rule => new(new SecurityIdentifier(Sid), Rights,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow);
    }

    // Only revoke entries we created. Preserve explicit permissions maintained by an administrator.
    internal static void ApplyGrants(ExpressConfiguration settings)
    {
        var file = Path.Combine(ExpressConfiguration.Root, "account-grants.json");
        var previous = File.Exists(file) ? System.Text.Json.JsonSerializer.Deserialize<Grant[]>(File.ReadAllText(file))! : [];
        var desired = new HashSet<Grant>();
        foreach (var app in settings.Apps.Where(a => a.Account.Length > 0))
        {
            var sid = Sid(app.Account).Value;
            var log = Path.Combine(ExpressConfiguration.Logs, app.Key);
            Directory.CreateDirectory(log);
            desired.Add(new Grant(log, sid, FileSystemRights.Modify));
            foreach (var folder in new[] { app.Folder }.Concat(app.Directories.Select(d => d.Folder)))
            {
                desired.Add(new Grant(folder, sid, FileSystemRights.ReadAndExecute));
                foreach (var name in new[] { "App_Data", "Data", "Log", "Logs" })
                    if (Directory.Exists(Path.Combine(folder, name)))
                        desired.Add(new Grant(Path.Combine(folder, name), sid, FileSystemRights.Modify));
            }
            foreach (var folder in app.WritePaths(false))
                if (Directory.Exists(folder)) desired.Add(new Grant(folder, sid, FileSystemRights.Modify));
        }
        var owned = previous.ToList();
        void Record() => AtomicFile.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(owned));
        foreach (var grant in previous.Except(desired))
        {
            if (Directory.Exists(grant.Folder))
            {
                WebDirectorySecurity.RejectReparseAncestors(grant.Folder);
                var acl = Directory.GetAccessControl(grant.Folder);
                acl.RemoveAccessRuleSpecific(grant.Rule);
                Directory.SetAccessControl(grant.Folder, acl);
            }
            owned.Remove(grant);
            Record();
        }
        foreach (var grant in desired)
        {
            WebDirectorySecurity.RejectReparseAncestors(grant.Folder);
            var acl = Directory.GetAccessControl(grant.Folder);
            if (acl.GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
                .Any(rule => rule.IdentityReference.Value == grant.Sid && rule.AccessControlType == AccessControlType.Allow)) continue;
            if (!owned.Contains(grant)) { owned.Add(grant); Record(); }
            acl.AddAccessRule(grant.Rule);
            Directory.SetAccessControl(grant.Folder, acl);
        }
    }

    internal static SecureString? Configure(ProcessStartInfo info, ExpressApp app)
    {
        if (app.Account == "") return null;
        var secret = ProtectedData.Unprotect(File.ReadAllBytes(Vault(app.CredentialId)),
            Encoding.UTF8.GetBytes(app.Account), DataProtectionScope.LocalMachine);
        try
        {
            var password = new SecureString();
            for (int i = 0; i < secret.Length; i += 2) password.AppendChar((char)(secret[i] | secret[i+1] << 8));
            password.MakeReadOnly();
            info.UserName = app.Account;
            info.Domain = Environment.MachineName;
            info.Password = password;
            info.LoadUserProfile = true;
            return password;
        }
        finally { Array.Clear(secret, 0, secret.Length); }
    }
}
