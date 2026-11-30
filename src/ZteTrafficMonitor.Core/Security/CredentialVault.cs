using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ZteTrafficMonitor.Core.Security;

public sealed record RouterCredentials(string Username, string Password)
{
    /// <summary>Never print the password, even by accident (records print all members by default).</summary>
    public override string ToString() => $"RouterCredentials {{ Username = {Username}, Password = *** }}";
}

public enum CredentialScope
{
    /// <summary>Readable by the Windows service (DPAPI machine key + restricted folder ACL).</summary>
    Machine,

    /// <summary>Readable only by the current Windows user (portable mode / desktop tools).</summary>
    CurrentUser,
}

/// <summary>
/// Stores router credentials encrypted with Windows DPAPI. The password is never written to
/// settings, logs, reports or the repository.
/// </summary>
[SupportedOSPlatform("windows")]
public static class CredentialVault
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("ZteTrafficMonitor/router-credentials/v1");

    private sealed class Payload
    {
        public string Username { get; set; } = string.Empty;

        public string Password { get; set; } = string.Empty;
    }

    public static void Save(RouterCredentials credentials, CredentialScope scope, string filePath)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        var json = JsonSerializer.Serialize(new Payload { Username = credentials.Username, Password = credentials.Password });
        var plain = Encoding.UTF8.GetBytes(json);
        try
        {
            var protectedBytes = ProtectedData.Protect(plain, Entropy, ToDpapiScope(scope));
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var temp = filePath + ".tmp";
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }

            File.WriteAllBytes(temp, protectedBytes);
            try
            {
                File.Move(temp, filePath, overwrite: true);
            }
            catch (UnauthorizedAccessException) when (File.Exists(filePath))
            {
                // An older file whose own permissions do not allow replacing it. The folder's
                // permissions still allow removing it, so the new file takes its place.
                File.Delete(filePath);
                File.Move(temp, filePath);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public static RouterCredentials? Load(CredentialScope scope, string filePath) => Load(scope, filePath, out _);

    /// <summary>Loads the credentials; <paramref name="problem"/> explains why a saved file could not be used.</summary>
    public static RouterCredentials? Load(CredentialScope scope, string filePath, out string? problem)
    {
        problem = null;
        if (!File.Exists(filePath))
        {
            return null;
        }

        byte[]? plain = null;
        try
        {
            var protectedBytes = File.ReadAllBytes(filePath);
            plain = ProtectedData.Unprotect(protectedBytes, Entropy, ToDpapiScope(scope));
            var payload = JsonSerializer.Deserialize<Payload>(Encoding.UTF8.GetString(plain));
            if (payload is null || string.IsNullOrEmpty(payload.Username))
            {
                problem = "the saved file contains no user name";
                return null;
            }

            return new RouterCredentials(payload.Username, payload.Password);
        }
        catch (CryptographicException ex)
        {
            problem = "decryption failed: " + ex.Message;
            return null;
        }
        catch (JsonException ex)
        {
            problem = "unreadable content: " + ex.Message;
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            problem = "access denied: " + ex.Message;
            return null;
        }
        catch (IOException ex)
        {
            problem = "file error: " + ex.Message;
            return null;
        }
        finally
        {
            if (plain is not null)
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }
    }

    public static bool Exists(string filePath) => File.Exists(filePath);

    public static void Delete(string filePath)
    {
        if (File.Exists(filePath))
        {
            File.Delete(filePath);
        }
    }

    private static DataProtectionScope ToDpapiScope(CredentialScope scope) =>
        scope == CredentialScope.Machine ? DataProtectionScope.LocalMachine : DataProtectionScope.CurrentUser;
}
