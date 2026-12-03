namespace CriarVmWindows;

/// <summary>Uma VM que já existe no Hyper-V, para a página Máquinas.</summary>
public sealed class VmListItem
{
    public required string Name { get; init; }
    public required string State { get; init; }
    public required int MemoryGb { get; init; }
    public required int Processors { get; init; }
    public required int Generation { get; init; }
    public required string[] Disks { get; init; }

    public string StateLabel => State switch
    {
        "Running" => "A correr",
        "Off" => "Desligada",
        "Saved" => "Guardada",
        "Paused" => "Em pausa",
        "Starting" => "A iniciar",
        "Stopping" => "A desligar",
        "Saving" => "A guardar",
        "Pausing" => "A pausar",
        _ => State
    };

    public string Details => $"{MemoryGb} GB · {Processors} processadores · geração {Generation}";

    public string DiskLabel => Disks.Length == 0
        ? ""
        : "Discos: " + string.Join(", ", Disks.Select(Path.GetFileName));

    /// <summary>Conta guardada pelo gestor para esta VM, ou nulo se não houver credenciais guardadas.</summary>
    public string? CredentialUser { get; set; }

    public string CredentialLabel => CredentialUser is null
        ? "Credenciais não guardadas"
        : $"Conta guardada: {CredentialUser}";

    public bool CanStart => State is "Off" or "Saved" or "Paused";
    public bool CanStop => State is "Running" or "Paused";
}
