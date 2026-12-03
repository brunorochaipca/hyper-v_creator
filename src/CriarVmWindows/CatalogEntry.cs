using System.ComponentModel;

namespace CriarVmWindows;

/// <summary>Um ISO oficial no catálogo: por descarregar, a descarregar, ou já no disco.</summary>
public sealed class CatalogEntry : INotifyPropertyChanged
{
    private readonly List<LibraryImage> _files = [];
    private string _status = "Ainda não está descarregado.";
    private double _progress;
    private bool _isDownloading;
    private bool _isIndeterminate = true;
    private bool _isActionEnabled = true;

    public CatalogEntry(WindowsProduct product) => Product = product;

    public WindowsProduct Product { get; }
    public string Heading => Product.Heading;
    public string EditionsLabel => Product.EditionsLabel;
    public string Summary => Product.Summary;
    public string ProductId => Product.Id;

    public IReadOnlyList<LibraryImage> Files => _files;
    public bool HasFile => _files.Count > 0;
    public bool CanDownload => Product.DownloadEditions.Any(edition =>
        !_files.Any(file => file.IsReady && file.Edition?.Id == edition.Id));

    public string Status
    {
        get => _status;
        private set
        {
            if (_status == value)
                return;
            _status = value;
            Raise(nameof(Status));
        }
    }

    public double Progress
    {
        get => _progress;
        private set
        {
            if (Math.Abs(_progress - value) < 0.1)
                return;
            _progress = value;
            Raise(nameof(Progress));
        }
    }

    public bool IsDownloading
    {
        get => _isDownloading;
        private set
        {
            if (_isDownloading == value)
                return;
            _isDownloading = value;
            Raise(nameof(IsDownloading));
            Raise(nameof(ProgressVisibility));
            Raise(nameof(DownloadVisibility));
            Raise(nameof(DeleteVisibility));
            Raise(nameof(ActionLabel));
        }
    }

    public bool IsIndeterminate
    {
        get => _isIndeterminate;
        private set
        {
            if (_isIndeterminate == value)
                return;
            _isIndeterminate = value;
            Raise(nameof(IsIndeterminate));
        }
    }

    public bool IsActionEnabled
    {
        get => _isActionEnabled;
        set
        {
            if (_isActionEnabled == value)
                return;
            _isActionEnabled = value;
            Raise(nameof(IsActionEnabled));
        }
    }

    public string ActionLabel => IsDownloading ? "Cancelar" : "Descarregar";

    public Microsoft.UI.Xaml.Visibility ProgressVisibility =>
        IsDownloading ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility DownloadVisibility =>
        IsDownloading || CanDownload
            ? Microsoft.UI.Xaml.Visibility.Visible
            : Microsoft.UI.Xaml.Visibility.Collapsed;

    public Microsoft.UI.Xaml.Visibility DeleteVisibility =>
        !IsDownloading && HasFile
            ? Microsoft.UI.Xaml.Visibility.Visible
            : Microsoft.UI.Xaml.Visibility.Collapsed;

    public void SetDownloads(IEnumerable<StoredIso> files)
    {
        _files.Clear();
        foreach (var file in files)
        {
            var edition = WindowsCatalog.MatchEdition(file.Name);
            var ready = file.Bytes > (edition is null ? 4L : 2L) * 1024 * 1024 * 1024;
            _files.Add(new LibraryImage(file.FullPath, file.Name, file.Bytes, edition, ready));
        }

        Status = _files.Count == 0
            ? "Ainda não está descarregado."
            : string.Join(", ", _files.Select(Describe));
        Raise(nameof(HasFile));
        Raise(nameof(CanDownload));
        Raise(nameof(ActionLabel));
        Raise(nameof(DownloadVisibility));
        Raise(nameof(DeleteVisibility));
    }

    private static string Describe(LibraryImage file)
    {
        var size = FormatSize(file.Bytes);
        var name = file.Edition?.Label ?? "ISO";
        return file.IsReady ? $"{name} no disco · {size}" : $"{name} incompleto ({size})";
    }

    public void BeginDownload()
    {
        IsDownloading = true;
        IsIndeterminate = true;
        Progress = 0;
        Status = "A preparar a descarga…";
    }

    /// <summary>
    /// Uma fase sem percentagem (procurar a compilação, juntar a imagem): a barra volta a ser indeterminada,
    /// em vez de ficar cheia a 100% durante os minutos que a junção demora.
    /// </summary>
    public void ReportDetail(string text)
    {
        IsIndeterminate = true;
        Status = text;
    }

    public void ReportProgress(int percent, long doneMb, long totalMb)
    {
        IsIndeterminate = false;
        Progress = percent;
        Status = $"{percent}% · {doneMb:N0} de {totalMb:N0} MB";
    }

    public void EndDownload() => IsDownloading = false;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    internal static string FormatSize(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024)
            return $"{bytes / (1024d * 1024 * 1024):0.0} GB";
        return $"{bytes / (1024d * 1024):0} MB";
    }
}

/// <summary>Uma imagem do selector no formulário de criação.</summary>
public sealed class IsoChoice
{
    public required string Label { get; init; }
    public required string Path { get; init; }
    public long Bytes { get; init; }
    public WindowsProduct? Product { get; init; }
    public string? EditionName { get; init; }
}

/// <summary>Uma imagem já guardada na biblioteca.</summary>
public sealed record LibraryImage(string Path, string Name, long Bytes, DownloadableEdition? Edition, bool IsReady);

/// <summary>Um ISO encontrado na pasta de descargas.</summary>
public sealed record StoredIso(string Name, string FullPath, long Bytes);
