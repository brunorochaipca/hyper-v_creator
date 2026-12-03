namespace CriarVmWindows;

/// <summary>Uma versão do Windows que se pode instalar numa VM, ou um ISO à escolha.</summary>
public sealed class WindowsProduct
{
    public required string Id { get; init; }

    /// <summary>"11", "10" ou "iso". Serve para o filtro do catálogo.</summary>
    public required string Family { get; init; }

    /// <summary>Versão do Windows pedida ao Windows Update ("10" ou "11"). Ignorada quando se usa um ISO próprio.</summary>
    public required string WindowsVersion { get; init; }

    /// <summary>Versão de funcionalidades pedida ao Windows Update, por exemplo 26H2.</summary>
    public required string WindowsRelease { get; init; }

    public required string Title { get; init; }
    public required string Year { get; init; }
    public required string Summary { get; init; }
    public required string EditionsLabel { get; init; }
    public required string ActionLabel { get; init; }
    public required string SuggestedName { get; init; }
    public required string DefaultEdition { get; init; }
    public required string[] EditionNames { get; init; }

    /// <summary>Edições que a descarga pede, uma de cada vez.</summary>
    public required DownloadableEdition[] DownloadEditions { get; init; }
    public bool IsOwnIso { get; init; }

    public string Heading => string.IsNullOrEmpty(Year) ? Title : $"{Title} {Year}";

    public bool Matches(string query)
    {
        if (query.Length == 0)
            return true;
        return Heading.Contains(query, StringComparison.CurrentCultureIgnoreCase)
            || Summary.Contains(query, StringComparison.CurrentCultureIgnoreCase)
            || EditionsLabel.Contains(query, StringComparison.CurrentCultureIgnoreCase);
    }
}

/// <summary>
/// Versões que o catálogo descarrega do Windows Update, mais a opção de usar um ISO já descarregado.
/// </summary>
public static class WindowsCatalog
{
    public static WindowsProduct Featured => Products[0];

    public static IReadOnlyList<WindowsProduct> Products { get; } =
    [
        new WindowsProduct
        {
            Id = "win11-26h2",
            Family = "11",
            WindowsVersion = "11",
            WindowsRelease = "26H2",
            Title = "Windows 11",
            Year = "26H2",
            Summary = "Imagem em português de Portugal, só da edição escolhida. A VM arranca no ambiente de trabalho, sem passar pelo instalador.",
            EditionsLabel = "Home ou Pro",
            ActionLabel = "Criar VM",
            SuggestedName = "LABWIN11",
            DefaultEdition = "Windows 11 Pro",
            EditionNames = ["Windows 11 Pro", "Windows 11 Home", "Windows 11 Education", "Windows 11 Pro Education"],
            DownloadEditions =
            [
                new DownloadableEdition { Id = "Pro", Label = "Pro", UupEdition = "professional", ImageName = "Windows 11 Pro" },
                new DownloadableEdition { Id = "Home", Label = "Home", UupEdition = "core", ImageName = "Windows 11 Home" }
            ]
        },
        new WindowsProduct
        {
            Id = "win10-22h2",
            Family = "10",
            WindowsVersion = "10",
            WindowsRelease = "22H2",
            Title = "Windows 10",
            Year = "22H2",
            Summary = "A última versão do Windows 10, só da edição escolhida. O Windows fica instalado no disco antes da VM arrancar.",
            EditionsLabel = "Home ou Pro",
            ActionLabel = "Criar VM",
            SuggestedName = "LABWIN10",
            DefaultEdition = "Windows 10 Pro",
            EditionNames = ["Windows 10 Pro", "Windows 10 Home", "Windows 10 Education", "Windows 10 Pro Education"],
            DownloadEditions =
            [
                new DownloadableEdition { Id = "Pro", Label = "Pro", UupEdition = "professional", ImageName = "Windows 10 Pro" },
                new DownloadableEdition { Id = "Home", Label = "Home", UupEdition = "core", ImageName = "Windows 10 Home" }
            ]
        }
    ];

    public static WindowsProduct? Find(string id) =>
        Products.FirstOrDefault(product => product.Id == id);

    /// <summary>Nome do ISO antigo, com várias edições, na pasta de imagens.</summary>
    public static string IsoFileName(WindowsProduct product) =>
        $"Win{product.WindowsVersion}_{product.WindowsRelease}_pt-PT_x64.iso";

    /// <summary>Imagem de uma só edição. É o que a descarga passa a guardar.</summary>
    public static string ImageFileName(WindowsProduct product, DownloadableEdition edition) =>
        $"Win{product.WindowsVersion}_{product.WindowsRelease}_pt-PT_{edition.Id}_x64.esd";

    public static WindowsProduct? MatchProduct(string fileName) =>
        Products.FirstOrDefault(product =>
            string.Equals(IsoFileName(product), fileName, StringComparison.OrdinalIgnoreCase)
            || product.DownloadEditions.Any(edition =>
                string.Equals(ImageFileName(product, edition), fileName, StringComparison.OrdinalIgnoreCase)));

    public static DownloadableEdition? MatchEdition(string fileName)
    {
        foreach (var product in Products)
        {
            var edition = product.DownloadEditions.FirstOrDefault(candidate =>
                string.Equals(ImageFileName(product, candidate), fileName, StringComparison.OrdinalIgnoreCase));
            if (edition is not null)
                return edition;
        }
        return null;
    }
}

/// <summary>Uma edição que se descarrega sozinha, sem o ISO de instalação.</summary>
public sealed class DownloadableEdition
{
    public required string Id { get; init; }
    public required string Label { get; init; }

    /// <summary>Valor de edition na API do UUP Dump, por exemplo professional.</summary>
    public required string UupEdition { get; init; }

    /// <summary>Nome da imagem que o DISM mostra, por exemplo Windows 11 Pro.</summary>
    public required string ImageName { get; init; }
}
