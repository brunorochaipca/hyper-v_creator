using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CriarVmWindows;

/// <summary>A conta local de uma VM, tal como foi escolhida ao criá-la.</summary>
public sealed record SavedCredential(string VmName, string UserName, string Password);

/// <summary>Uma entrada no ficheiro. A palavra-passe fica cifrada com o DPAPI, nunca em texto simples.</summary>
public sealed class StoredCredential
{
    public string VmName { get; set; } = "";
    public string UserName { get; set; } = "";
    public string ProtectedPassword { get; set; } = "";
    public DateTimeOffset SavedAt { get; set; }
}

// O WinUI corta código com PublishTrimmed, por isso a serialização é gerada na compilação, sem reflexão.
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(List<StoredCredential>))]
internal sealed partial class CredentialJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Guarda as credenciais das VMs criadas por esta aplicação, para o utilizador as ver mais tarde em Máquinas.
/// O ficheiro fica em %LocalAppData%\CriarVmWindows\credentials.json. A palavra-passe é cifrada com o DPAPI
/// para a conta de Windows atual: outro utilizador (ou outro PC) que copie o ficheiro não a consegue ler.
/// </summary>
public static class CredentialStore
{
    private static readonly object Gate = new();

    // Entropia fixa da aplicação. Não é um segredo; só impede que outro programa use o mesmo blob sem querer.
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("CriarVmWindows.Credentials.v1");

    public static string FilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CriarVmWindows",
        "credentials.json");

    /// <summary>Há uma entrada para a VM (mesmo que já não se consiga ler).</summary>
    public static bool Exists(string vmName) => UserName(vmName) is not null;

    /// <summary>O nome da conta guardada, ou nulo se não houver entrada. Não decifra nada.</summary>
    public static string? UserName(string vmName)
    {
        lock (Gate)
            return Find(Load(), vmName)?.UserName;
    }

    /// <summary>Devolve a credencial decifrada. Falha (falso) se não existir ou se pertencer a outro utilizador do Windows.</summary>
    public static bool TryRead(string vmName, out SavedCredential? credential)
    {
        credential = null;
        StoredCredential? entry;
        lock (Gate)
            entry = Find(Load(), vmName);
        if (entry is null)
            return false;

        try
        {
            var plain = ProtectedData.Unprotect(Convert.FromBase64String(entry.ProtectedPassword), Entropy, DataProtectionScope.CurrentUser);
            credential = new SavedCredential(entry.VmName, entry.UserName, Encoding.UTF8.GetString(plain));
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return false;
        }
    }

    /// <summary>Guarda (ou substitui) a credencial da VM. Lança uma exceção se não conseguir escrever o ficheiro.</summary>
    public static void Save(string vmName, string userName, string password)
    {
        var protectedBytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(password), Entropy, DataProtectionScope.CurrentUser);
        lock (Gate)
        {
            var all = Load();
            all.RemoveAll(entry => Same(entry.VmName, vmName));
            all.Add(new StoredCredential
            {
                VmName = vmName,
                UserName = userName,
                ProtectedPassword = Convert.ToBase64String(protectedBytes),
                SavedAt = DateTimeOffset.Now
            });
            Write(all);
        }
    }

    /// <summary>Esquece a credencial da VM. Não faz nada se não existir; nunca lança exceções.</summary>
    public static void Forget(string vmName)
    {
        try
        {
            lock (Gate)
            {
                var all = Load();
                if (all.RemoveAll(entry => Same(entry.VmName, vmName)) > 0)
                    Write(all);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // O ficheiro pode estar bloqueado; a entrada fica e pode ser esquecida mais tarde.
        }
    }

    private static bool Same(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static StoredCredential? Find(List<StoredCredential> all, string vmName) =>
        all.FirstOrDefault(entry => Same(entry.VmName, vmName));

    private static List<StoredCredential> Load()
    {
        try
        {
            if (!File.Exists(FilePath))
                return [];
            var json = File.ReadAllText(FilePath, Encoding.UTF8);
            return JsonSerializer.Deserialize(json, CredentialJsonContext.Default.ListStoredCredential) ?? [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Um ficheiro ilegível não pode impedir a criação de VMs: trata-se como se estivesse vazio.
            return [];
        }
    }

    private static void Write(List<StoredCredential> all)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var json = JsonSerializer.Serialize(all, CredentialJsonContext.Default.ListStoredCredential);
        // Escreve num ficheiro temporário e só depois substitui, para uma falha a meio não estragar o que já estava guardado.
        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, json, new UTF8Encoding(false));
        File.Move(temp, FilePath, overwrite: true);
    }
}
