using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;

namespace SlauLab.Data.GoogleAuth;

// A class rather than a record: ToString must never contain credentials.
internal sealed class StoredTokens
{
    public required string ClientId { get; init; }
    public required string Access { get; set; }
    public required string Refresh { get; init; }
    public required DateTimeOffset Expires { get; init; }
    public required string[] Scopes { get; init; }
}

internal interface ITokenStore
{
    StoredTokens? Read();
    void Write(StoredTokens value);
    void Delete();
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsTokenStore(string directory) : ITokenStore
{
    private readonly string path = Path.Combine(directory, "tokens.dpapi");

    public StoredTokens? Read()
    {
        if (!File.Exists(path)) return null;
        if (new FileInfo(path).Length > 65536) throw new InvalidDataException();
        byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
        try
        {
            return JsonSerializer.Deserialize<StoredTokens>(plain) ?? throw new InvalidDataException();
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public void Write(StoredTokens value)
    {
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(value);
        byte[] encrypted;
        try
        {
            encrypted = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }

        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, $"{Guid.NewGuid():N}.dpapi.tmp");
        try
        {
            File.WriteAllBytes(temporary, encrypted);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    public void Delete() => File.Delete(path);
}
