namespace CriarVmWindows;

/// <summary>Tudo o que o utilizador escolhe. <see cref="IsoPath"/> é a imagem (.iso, .esd ou .wim) já no disco: a descarga faz-se no catálogo.</summary>
public sealed record VmOptions(
    string Name,
    string UserName,
    string Password,
    string Edition,
    string IsoPath,
    int StartMemGb,
    int MaxMemGb,
    int Processors,
    int DiskGb,
    int Generation,
    string? SwitchName,
    string? Folder,
    string? IsoSha256,
    string WindowsVersion,
    string WindowsRelease,
    bool SaveCredentials = true);
