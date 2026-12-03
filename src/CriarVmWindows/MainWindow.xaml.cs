using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using WinRT.Interop;

namespace CriarVmWindows;

public sealed partial class MainWindow : Window
{
    private static readonly string[] StepTitles =
    [
        "Preparar a criação",
        "Criar o disco virtual",
        "Instalar o Windows no disco",
        "Configurar a VM",
        "Arrancar a VM"
    ];

    private readonly ObservableCollection<StepItem> _steps = [];
    private readonly StringBuilder _log = new();
    private readonly IntPtr _hwnd;

    private bool _ready;
    private bool _running;
    private bool _fixing;
    private bool _showingResult;
    private bool _lastSucceeded;
    private string? _pendingStartVm;
    private VmOptions? _lastOptions;
    private bool _closeAfterRun;
    private bool _closeDialogOpen;
    private bool _hyperVOk = true;
    private int _currentStep;
    private int _editionRequest;
    private string? _editionsFor;
    private string _lastVmName = "";
    private CancellationTokenSource? _cts;
    private readonly List<CatalogEntry> _catalog = WindowsCatalog.Products.Select(product => new CatalogEntry(product)).ToList();
    private IReadOnlyList<StoredIso> _library = [];
    private WindowsProduct? _product;
    private string _appliedSuggestion = "LABWIN10";
    private string? _browsedIso;
    private IsoChoice? _currentChoice;
    private bool _isoLock;
    private bool _machinesBusy;
    private bool _navLock;
    private CancellationTokenSource? _downloadCts;

    public MainWindow()
    {
        InitializeComponent();

        Title = "Criar VM Windows";
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        _hwnd = WindowNative.GetWindowHandle(this);
        SetInitialSize();

        StepsList.ItemsSource = _steps;
        CatalogList.ItemsSource = _catalog;

        // Um InfoBar fechado fica «visível» com altura zero, e o espaçamento dos StackPanel conta na mesma:
        // aparecem folgas vazias entre cartões. Esconde-os de vez enquanto estão fechados.
        foreach (var bar in new[] { HyperVBar, NoImageBar, DownloadBar, CatalogBar, MachinesBar, ResultBar })
        {
            bar.Visibility = bar.IsOpen ? Visibility.Visible : Visibility.Collapsed;
            bar.RegisterPropertyChangedCallback(InfoBar.IsOpenProperty, (sender, _) =>
            {
                var changed = (InfoBar)sender;
                changed.Visibility = changed.IsOpen ? Visibility.Visible : Visibility.Collapsed;
            });
        }
        UpdateNameHint();
        UpdateVersionText(Nav.IsPaneOpen);

        AppWindow.Closing += AppWindow_Closing;
        Root.Loaded += async (_, _) =>
        {
            await InitializeHyperVAsync();
            await RefreshIsoLibraryAsync();
        };

        _ready = true;
        Nav.SelectedItem = CreateNav;
    }

    // ----- Janela -----

    // Estes eventos disparam no início da animação (PaneOpened/PaneClosed só no fim), por isso o texto muda a tempo.
    private void Nav_PaneOpening(NavigationView sender, object args) => UpdateVersionText(open: true);

    private void Nav_PaneClosing(NavigationView sender, NavigationViewPaneClosingEventArgs args) => UpdateVersionText(open: false);

    // Com o menu aberto diz «Versão 3.0.0»; encolhido só cabe o número, centrado na faixa estreita.
    private void UpdateVersionText(bool open)
    {
        if (open)
        {
            VersionText.Text = $"Versão {AppVersion()}";
            VersionText.Width = double.NaN;
            VersionText.TextAlignment = TextAlignment.Left;
            VersionText.Margin = new Thickness(16, 0, 16, 12);
        }
        else
        {
            // O contentor do rodapé ajusta-se ao texto, por isso o texto ocupa a faixa toda e centra-se nela.
            VersionText.Text = AppVersion();
            VersionText.Width = Nav.CompactPaneLength;
            VersionText.TextAlignment = TextAlignment.Center;
            VersionText.Margin = new Thickness(0, 0, 0, 12);
        }
        VersionText.HorizontalAlignment = HorizontalAlignment.Left;
    }

    private static string AppVersion()
    {
        var v = typeof(MainWindow).Assembly.GetName().Version;
        return v is null ? "" : $"{v.Major}.{v.Minor}.{v.Build}";
    }

    private void SetInitialSize()
    {
        var scale = GetDpiForWindow(_hwnd) / 96.0;
        var work = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
        var width = Math.Min((int)(1100 * scale), work.Width);
        var height = Math.Min((int)(900 * scale), work.Height);
        AppWindow.MoveAndResize(new RectInt32(
            work.X + (work.Width - width) / 2,
            work.Y + (work.Height - height) / 2,
            width,
            height));
    }

    private async void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!_running && !_fixing && _downloadCts is null)
            return;

        args.Cancel = true;
        if (_closeDialogOpen)
            return;

        _closeDialogOpen = true;
        try
        {
            if (_downloadCts is not null)
            {
                var downloadDialog = new ContentDialog
                {
                    XamlRoot = Root.XamlRoot,
                    Title = "A descarga ainda está a correr",
                    Content = "Se saíres agora, a descarga é cancelada. O que já foi descarregado é apagado.",
                    PrimaryButtonText = "Cancelar e sair",
                    CloseButtonText = "Continuar a descarregar",
                    DefaultButton = ContentDialogButton.Close
                };
                if (await downloadDialog.ShowAsync() == ContentDialogResult.Primary)
                {
                    _closeAfterRun = true;
                    _downloadCts.Cancel();
                }
                return;
            }

            // A correção não se interrompe: o disco da VM está aberto neste Windows enquanto é escrita.
            if (_fixing)
            {
                await new ContentDialog
                {
                    XamlRoot = Root.XamlRoot,
                    Title = "A correção ainda está a correr",
                    Content = "Espera até terminar (demora cerca de um a dois minutos). Se saíres a meio, o disco da VM pode ficar aberto.",
                    CloseButtonText = "Esperar"
                }.ShowAsync();
                return;
            }

            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                Title = "A criação ainda está a correr",
                Content = "Se saíres agora, a criação é cancelada e o que já foi criado é removido.",
                PrimaryButtonText = "Cancelar e sair",
                CloseButtonText = "Continuar a criar",
                DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                _closeAfterRun = true;
                if (_cts is null)
                {
                    // Não há nada a cancelar: sem isto a janela ficava à espera de uma criação que não existe.
                    _running = false;
                    Close();
                }
                else
                {
                    _cts.Cancel();
                }
            }
        }
        finally
        {
            _closeDialogOpen = false;
        }
    }

    // ----- Hyper-V -----

    private async Task InitializeHyperVAsync()
    {
        var status = await VmRunner.ProbeHyperVAsync();
        if (!status.Available)
        {
            _hyperVOk = false;
            HyperVBar.Title = "O Hyper-V não está disponível";
            HyperVBar.Message = "Ativa o Hyper-V em «Ativar ou desativar funcionalidades do Windows», reinicia o computador e abre a aplicação outra vez."
                + (string.IsNullOrWhiteSpace(status.Error) ? "" : $"\n\nDetalhe: {status.Error}");
            HyperVBar.IsOpen = true;
            CreateButton.IsEnabled = false;
            return;
        }

        foreach (var name in status.Switches)
            SwitchBox.Items.Add(name);

        if (status.Switches.Count == 0)
        {
            HyperVBar.Title = "Não há comutadores virtuais";
            HyperVBar.Message = "Cria um comutador no Gestor do Hyper-V para a VM ter rede. Sem ele a criação não avança.";
            HyperVBar.IsOpen = true;
        }
    }

    // ----- Escolha da imagem e da edição -----

    private string? SelectedIsoPath => (IsoBox.SelectedItem as IsoChoice)?.Path;

    private void IsoBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isoLock || !_ready)
            return;
        if (IsoBox.SelectedItem is not IsoChoice choice)
            return;

        ClearError(IsoError);
        ApplyIsoChoice(choice);
    }

    /// <summary>Escolher um ficheiro .iso, .esd ou .wim que já está no PC. Fica na lista como a imagem escolhida.</summary>
    private async void BrowseIso_Click(object sender, RoutedEventArgs e)
    {
        var file = NativeDialogs.OpenFile(_hwnd, "Escolher a imagem do Windows",
            "Imagem do Windows (*.iso;*.esd;*.wim)\0*.iso;*.esd;*.wim\0Todos os ficheiros\0*.*\0");
        if (file is null)
            return;

        ClearError(IsoError);
        _browsedIso = file;
        await RefreshIsoChoicesAsync(file);
    }

    /// <summary>
    /// Mostra o que foi escolhido numa só linha: a edição (quando não há nada a escolher), o ficheiro e o tamanho.
    /// </summary>
    private void UpdateIsoDetail()
    {
        if (_currentChoice is null)
        {
            IsoDetail.Visibility = Visibility.Collapsed;
            return;
        }

        var parts = new List<string>();
        if (EditionPanel.Visibility == Visibility.Collapsed && EditionBox.SelectedItem is string edition)
            parts.Add(edition);
        parts.Add(Path.GetFileName(_currentChoice.Path));
        if (_currentChoice.Bytes > 0)
            parts.Add(CatalogEntry.FormatSize(_currentChoice.Bytes));
        IsoDetail.Text = string.Join(" · ", parts);
        IsoDetail.Visibility = Visibility.Visible;
    }

    /// <summary>Não há imagem escolhida: esconde edição, detalhes e SHA-256, que só fazem sentido com uma imagem.</summary>
    private void ClearIsoChoice()
    {
        _currentChoice = null;
        _product = null;
        _editionRequest++;
        _editionsFor = null;
        EditionRing.IsActive = false;
        EditionRing.Visibility = Visibility.Collapsed;
        EditionBox.ItemsSource = null;
        EditionPanel.Visibility = Visibility.Collapsed;
        HashPanel.Visibility = Visibility.Collapsed;
        UpdateIsoDetail();
    }

    private void ApplyIsoChoice(IsoChoice choice)
    {
        _currentChoice = choice;
        _product = choice.Product;
        _editionRequest++;
        _editionsFor = null;
        EditionRing.IsActive = false;
        EditionRing.Visibility = Visibility.Collapsed;
        EditionBox.IsEnabled = true;

        // As imagens do catálogo são verificadas parte a parte ao descarregar; o SHA-256 é só para ficheiros próprios.
        HashPanel.Visibility = choice.EditionName is null ? Visibility.Visible : Visibility.Collapsed;

        if (choice.EditionName is not null && choice.Product is not null)
        {
            EditionHint.Visibility = Visibility.Collapsed;
            SetEditions([choice.EditionName]);
            EditionBox.SelectedItem = choice.EditionName;
            SuggestName(choice.Product.SuggestedName);
            UpdateIsoDetail();
            return;
        }

        if (choice.Product is { EditionNames.Length: > 0 } product)
        {
            EditionHint.Visibility = Visibility.Collapsed;
            SetEditions(product.EditionNames);
            EditionBox.SelectedItem = product.DefaultEdition;
            SuggestName(product.SuggestedName);
            UpdateIsoDetail();
            return;
        }

        SuggestName(null);
        UpdateIsoDetail();
        _ = LoadEditionsAsync();
    }

    private void SuggestName(string? suggestion)
    {
        if (suggestion is null)
            return;
        var current = NameBox.Text.Trim();
        if (current.Length == 0 || string.Equals(current, _appliedSuggestion, StringComparison.OrdinalIgnoreCase))
        {
            NameBox.Text = suggestion;
            _appliedSuggestion = suggestion;
        }
    }

    private string[] CurrentEditions() =>
        _product is { EditionNames.Length: > 0 } product
            ? product.EditionNames
            : WindowsCatalog.Featured.EditionNames;

    private void SetEditions(IReadOnlyList<string> editions)
    {
        var previous = EditionBox.SelectedItem as string;
        EditionBox.ItemsSource = editions;
        var preferred = _product?.DefaultEdition;
        EditionBox.SelectedItem = previous is not null && editions.Contains(previous)
            ? previous
            : editions.FirstOrDefault(name => name == preferred)
              ?? editions.FirstOrDefault(name => name is "Windows 11 Pro" or "Windows 10 Pro")
              ?? editions.FirstOrDefault();

        // Com uma só edição não há nada a escolher: fica na linha de detalhe da imagem, sem uma caixa à parte.
        EditionPanel.Visibility = editions.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Lê do ficheiro as edições que ele realmente tem, para não haver erros de escrita.</summary>
    private async Task LoadEditionsAsync()
    {
        var path = SelectedIsoPath ?? "";
        if (path.Length == 0 || !File.Exists(path))
        {
            EditionBox.ItemsSource = null;
            EditionPanel.Visibility = Visibility.Collapsed;
            EditionHint.Visibility = Visibility.Collapsed;
            UpdateIsoDetail();
            return;
        }
        if (string.Equals(path, _editionsFor, StringComparison.OrdinalIgnoreCase) || _running)
            return;

        var request = ++_editionRequest;
        EditionPanel.Visibility = Visibility.Visible;
        EditionRing.Visibility = Visibility.Visible;
        EditionRing.IsActive = true;
        EditionBox.IsEnabled = false;
        EditionHint.Text = "A ler as edições do ficheiro…";
        EditionHint.Visibility = Visibility.Visible;

        var (editions, error) = await VmRunner.ListEditionsAsync(path);
        if (request != _editionRequest)
            return;

        EditionRing.IsActive = false;
        EditionRing.Visibility = Visibility.Collapsed;
        EditionBox.IsEnabled = true;

        if (error is null)
        {
            _editionsFor = path;
            SetEditions(editions);
            EditionHint.Text = $"{editions.Count} edições encontradas no ficheiro.";
        }
        else
        {
            _editionsFor = null;
            SetEditions(CurrentEditions());
            EditionHint.Text = $"Não consegui ler o ficheiro ({error}). Usei a lista habitual.";
        }
        UpdateIsoDetail();
    }

    // ----- Campos e validação -----

    private void NameBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_ready)
            return;
        ClearError(NameError);
        UpdateNameHint();
    }

    private void UpdateNameHint()
    {
        var computer = ComputerName(NameBox.Text.Trim(), UserBox.Text.Trim());
        NameHint.Text = $"Nome do computador dentro do Windows: {computer} (máximo 15 caracteres, só letras, números e hífenes).";
    }

    private static string KeepNameChars(string text) =>
        new(text.Where(ch => ch is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-').ToArray());

    /// <summary>
    /// Igual a Get-SafeComputerName do script. Se a conta tiver o nome do computador o Windows recusa
    /// pô-la nos Administradores, por isso o computador ganha o sufixo «-PC».
    /// </summary>
    private static string ComputerName(string name, string account)
    {
        var clean = KeepNameChars(name);
        if (clean.Length == 0)
            clean = "WIN10VM";
        if (clean.Length > 15)
            clean = clean[..15];
        if (string.Equals(clean, KeepNameChars(account), StringComparison.OrdinalIgnoreCase))
        {
            const string suffix = "-PC";
            if (clean.Length + suffix.Length > 15)
                clean = clean[..(15 - suffix.Length)];
            clean += suffix;
        }
        return clean;
    }

    private void Field_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_ready)
            return;
        ClearError(UserError);
        UpdateNameHint();
    }

    private void PasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_ready)
            ClearError(PasswordError);
    }

    private void Field_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_ready)
            ClearError(EditionError);
    }

    private void Field_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_ready)
            ClearError(AdvancedError);
    }

    private static void ShowError(TextBlock target, string message)
    {
        target.Text = message;
        target.Visibility = Visibility.Visible;
    }

    private static void ClearError(TextBlock target)
    {
        target.Text = "";
        target.Visibility = Visibility.Collapsed;
    }

    private VmOptions? ReadAndValidate()
    {
        Control? firstInvalid = null;

        void Fail(TextBlock error, string message, Control control)
        {
            ShowError(error, message);
            firstInvalid ??= control;
        }

        foreach (var error in new[] { NameError, UserError, PasswordError, IsoError, EditionError, AdvancedError, HashError })
            ClearError(error);

        var name = NameBox.Text.Trim();
        var user = UserBox.Text.Trim();
        var password = PasswordBox.Password;
        var iso = SelectedIsoPath;
        var edition = EditionBox.SelectedItem as string;

        if (name.Length == 0 || name.Any(ch => !(char.IsLetterOrDigit(ch) || ch is ' ' or '-' or '_')))
            Fail(NameError, "O nome só pode ter letras, números, espaços, hífenes e sublinhados.", NameBox);

        var invalidUserChars = "\"/\\[]:;|=,+*?<>";
        if (user.Length == 0)
            Fail(UserError, "Indica o nome da conta.", UserBox);
        else if (user.Length > 20 || user.Any(invalidUserChars.Contains) || user.EndsWith('.'))
            Fail(UserError, "O nome da conta tem no máximo 20 caracteres e não pode ter / \\ [ ] : ; | = , + * ? < > \" nem acabar em ponto.", UserBox);

        if (password.Length == 0)
            Fail(PasswordError, "Indica a palavra-passe.", PasswordBox);

        if (_downloadCts is not null)
            Fail(IsoError, "Há uma descarga a correr no catálogo. Espera que termine, ou cancela-a.", IsoBox);
        else if (iso is null || !File.Exists(iso))
            Fail(IsoError, "Escolhe um Windows descarregado ou procura uma imagem no PC.", IsoBox);

        if (edition is null)
            Fail(EditionError, "Escolhe a edição do Windows.", EditionBox);

        // O SHA-256 escondido (imagem do catálogo) não conta, mesmo que tenha ficado texto de uma escolha anterior.
        var hash = HashPanel.Visibility == Visibility.Visible
            ? HashBox.Text.Replace(" ", "").Replace("-", "").Trim()
            : "";
        if (hash.Length > 0 && (hash.Length != 64 || !hash.All(Uri.IsHexDigit)))
        {
            Fail(HashError, "O SHA-256 tem 64 caracteres hexadecimais (0-9 e A-F).", HashBox);
            AdvancedExpander.IsExpanded = true;
        }

        var startMem = ReadInt(StartMemBox);
        var maxMem = ReadInt(MaxMemBox);
        var cpus = ReadInt(CpuBox);
        var disk = ReadInt(DiskBox);
        if (startMem is null || maxMem is null || cpus is null || disk is null)
        {
            Fail(AdvancedError, "Preenche a memória, os processadores e o tamanho do disco.", StartMemBox);
            AdvancedExpander.IsExpanded = true;
        }
        else if (maxMem < startMem)
        {
            Fail(AdvancedError, "A memória máxima não pode ser menor do que a inicial.", MaxMemBox);
            AdvancedExpander.IsExpanded = true;
        }

        if (firstInvalid is not null)
        {
            firstInvalid.Focus(FocusState.Programmatic);
            return null;
        }

        var switchName = SwitchBox.SelectedIndex > 0 ? SwitchBox.SelectedItem as string : null;
        var folder = FolderBox.Text.Trim();
        return new VmOptions(
            name,
            user,
            password,
            edition!,
            iso!,
            startMem!.Value,
            maxMem!.Value,
            cpus!.Value,
            disk!.Value,
            GenerationBox.SelectedIndex == 0 ? 2 : 1,
            switchName,
            folder.Length == 0 ? null : folder,
            hash.Length == 0 ? null : hash.ToUpperInvariant(),
            _product?.WindowsVersion ?? "10",
            _product?.WindowsRelease ?? "22H2",
            SaveCredsBox.IsChecked == true);
    }

    private static int? ReadInt(NumberBox box) => double.IsNaN(box.Value) ? null : (int)Math.Round(box.Value);

    private void HashBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_ready)
            ClearError(HashError);
    }

    private void BrowseFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = NativeDialogs.PickFolder(_hwnd, "Escolher a pasta dos discos virtuais");
        if (folder is not null)
            FolderBox.Text = folder;
    }

    private void ResetFolderButton_Click(object sender, RoutedEventArgs e) => FolderBox.Text = "";

    // ----- Criação -----

    private async void CreateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_running)
            return;

        // Depois de uma criação o formulário está escondido: o botão serve para voltar a ele
        // ou, se a VM já ficou criada mas não arrancou, para a tentar arrancar outra vez.
        if (_showingResult)
        {
            if (_pendingStartVm is not null)
                await StartPendingAsync();
            else
                SetFormVisible(true);
            return;
        }

        var options = ReadAndValidate();
        if (options is null)
            return;

        // Avisa já no campo, em vez de falhar mais tarde: o Hyper-V não aceita duas VMs com o mesmo nome.
        CreateButton.IsEnabled = false;
        var existing = await VmRunner.ListVmNamesAsync();
        CreateButton.IsEnabled = _hyperVOk;
        if (existing.Contains(options.Name, StringComparer.OrdinalIgnoreCase))
        {
            ShowError(NameError, $"Já existe uma VM chamada «{options.Name}» no Hyper-V. Escolhe outro nome ou elimina-a em Máquinas.");
            NameBox.Focus(FocusState.Programmatic);
            return;
        }

        _lastOptions = options;
        _lastVmName = options.Name;
        ShowSummary(options);
        SetFormVisible(false);
        PrepareProgress();
        SetRunning(true);

        _cts = new CancellationTokenSource();
        var progress = new Progress<RunnerEvent>(OnRunnerEvent);
        var runner = new VmRunner();
        RunResult? result = null;
        string? failure = null;
        try
        {
            result = await Task.Run(() => runner.RunAsync(options, progress, _cts.Token));
        }
        catch (Exception ex)
        {
            failure = ex.Message;
        }

        var cancelled = result?.Cancelled == true;
        _cts.Dispose();
        _cts = null;
        SetRunning(false);

        // A VM só conta como criada se o script chegou a criá-la. Cancelar remove-a, por isso nesse caso não se guarda nada.
        if (!cancelled && result?.CreatedVm is { } createdVm)
            RememberCredentials(options, createdVm);

        if (cancelled)
            ShowCancelled();
        else if (failure is not null)
            ShowFailure(failure);
        else if (result!.Notice is not null)
            ShowNotice(result.Notice, result.CreatedVm);
        else if (result.ExitCode == 0)
            ShowSuccess(options);
        else
        {
            ShowFailure(LastMeaningfulLine() ?? "A criação falhou.");
            // A falha foi no arranque: a VM já está configurada, basta tentar arrancá-la.
            if (result.CreatedVm is not null && _currentStep >= StepTitles.Length)
                OfferResume(result.CreatedVm);
        }

        if (_closeAfterRun)
            Close();
    }

    /// <summary>
    /// Guarda a conta escolhida para a VM acabada de criar, se o utilizador deixou a opção marcada. Se não deixou,
    /// apaga uma entrada antiga com o mesmo nome, que já não corresponde a esta VM.
    /// </summary>
    private void RememberCredentials(VmOptions options, string vmName)
    {
        if (!options.SaveCredentials)
        {
            CredentialStore.Forget(vmName);
            AppendLog("As credenciais não foram guardadas, como pediste.");
            return;
        }

        try
        {
            CredentialStore.Save(vmName, options.UserName, options.Password);
            AppendLog($"Credenciais da conta «{options.UserName}» guardadas neste PC (palavra-passe cifrada).");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            AppendLog($"Não consegui guardar as credenciais: {ex.Message}");
        }
    }

    /// <summary>A VM já existe mas não arrancou: o botão principal passa a tentar só o arranque.</summary>
    private void OfferResume(string vmName)
    {
        _pendingStartVm = vmName;
        _lastVmName = vmName;
        CreateButton.Content = "Tentar iniciar a VM";
        BackButton.Visibility = Visibility.Visible;
    }

    private void BackButton_Click(object sender, RoutedEventArgs e)
    {
        // A VM criada fica no Hyper-V. Sugere outro nome para a próxima, para não chocar com ela.
        var pending = _pendingStartVm;
        SetFormVisible(true);
        if (pending is not null && string.Equals(NameBox.Text.Trim(), pending, StringComparison.OrdinalIgnoreCase))
            NameBox.Text = NextName(pending);
    }

    private async Task StartPendingAsync()
    {
        var name = _pendingStartVm!;
        _lastVmName = name;
        BackButton.Visibility = Visibility.Collapsed;
        ResultBar.IsOpen = false;
        _currentStep = _steps.Count;
        for (var i = 0; i < _steps.Count; i++)
        {
            _steps[i].Detail = "";
            _steps[i].State = i < _steps.Count - 1 ? StepState.Done : StepState.Running;
        }
        ProgressBar.IsIndeterminate = true;
        ProgressBar.Visibility = Visibility.Visible;
        ProgressHint.Text = "A iniciar a VM que já está criada…";
        TitleText.Text = "A iniciar a VM…";
        AppendLog($"A tentar iniciar a VM «{name}», que já estava criada.");
        SetRunning(true);

        _cts = new CancellationTokenSource();
        var progress = new Progress<RunnerEvent>(OnRunnerEvent);
        var runner = new VmRunner();
        RunResult? result = null;
        string? failure = null;
        try
        {
            result = await Task.Run(() => runner.StartExistingAsync(name, progress, _cts.Token));
        }
        catch (Exception ex)
        {
            failure = ex.Message;
        }

        var cancelled = result?.Cancelled == true;
        _cts.Dispose();
        _cts = null;
        SetRunning(false);

        if (cancelled)
        {
            MarkCurrentStepFailed();
            ShowResult(InfoBarSeverity.Informational, "Arranque cancelado", $"A VM «{name}» continua criada. Podes tentar iniciá-la outra vez.");
            AppendLog("Cancelado.");
            OfferResume(name);
        }
        else if (failure is not null)
        {
            ShowFailure(failure);
            OfferResume(name);
        }
        else if (result!.Notice is not null)
        {
            ShowNotice(result.Notice, name);
        }
        else if (result.ExitCode == 0 && _lastOptions is not null)
        {
            _pendingStartVm = null;
            ShowSuccess(_lastOptions);
        }
        else
        {
            ShowFailure(LastMeaningfulLine() ?? "Não consegui iniciar a VM.");
            OfferResume(name);
        }

        if (_closeAfterRun)
            Close();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_running || _cts is null)
            return;
        CancelButton.IsEnabled = false;
        ProgressHint.Text = _pendingStartVm is null
            ? "A cancelar e a limpar o que foi criado…"
            : "A cancelar o arranque (a VM não é apagada)…";
        _cts.Cancel();
    }

    /// <summary>
    /// Mostra o formulário ou, durante e depois da criação, só o resumo e o progresso,
    /// para tudo caber no ecrã sem deslocar a página.
    /// </summary>
    private void SetFormVisible(bool visible)
    {
        _showingResult = !visible;
        FormPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        IntroPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        SummaryCard.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        if (visible)
        {
            ProgressCard.Visibility = Visibility.Collapsed;
            OpenVmButton.Visibility = Visibility.Collapsed;
            FixSessionButton.Visibility = Visibility.Collapsed;
            CreateButton.Content = "Criar a VM";
            CreateButton.IsEnabled = _hyperVOk;
            _pendingStartVm = null;
            BackButton.Visibility = Visibility.Collapsed;
            if (_lastSucceeded && string.Equals(NameBox.Text.Trim(), _lastVmName, StringComparison.Ordinal))
                NameBox.Text = NextName(_lastVmName);
            _lastSucceeded = false;
        }
    }

    private void ShowSummary(VmOptions options)
    {
        SummaryTitle.Text = $"{options.Name} · {options.Edition}";
        SummaryDetail.Text =
            $"Conta «{options.UserName}» · {options.StartMemGb} GB de memória (até {options.MaxMemGb} GB) · {options.Processors} processadores · " +
            $"disco de {options.DiskGb} GB · geração {options.Generation} · imagem: {Path.GetFileName(options.IsoPath)}";
    }

    private void SetRunning(bool running)
    {
        _running = running;
        CancelButton.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.IsEnabled = running;
        CreateButton.IsEnabled = !running && _hyperVOk;
        OpenVmButton.Visibility = Visibility.Collapsed;
        FixSessionButton.Visibility = Visibility.Collapsed;
        SetNavigationLocked(running || _fixing);
        if (!running)
            TitleText.Text = "Criar VM Windows";
    }

    /// <summary>
    /// Durante a criação não se pode mudar de página. Os itens ficam visíveis mas desativados: esconder o painel
    /// deixava uma faixa vazia à esquerda e fazia o conteúdo saltar de sítio quando a criação começava.
    /// </summary>
    private void SetNavigationLocked(bool locked)
    {
        CreateNav.IsEnabled = !locked;
        CatalogNav.IsEnabled = !locked;
        MachinesNav.IsEnabled = !locked;
    }

    private void PrepareProgress()
    {
        _steps.Clear();
        foreach (var title in StepTitles)
            _steps.Add(new StepItem(title));
        _currentStep = 0;
        _log.Clear();
        LogText.Text = "";
        ResultBar.IsOpen = false;
        ProgressBar.IsIndeterminate = true;
        ProgressBar.Visibility = Visibility.Visible;
        ProgressHint.Text = "";
        ProgressCard.Visibility = Visibility.Visible;
        AppendLog("A criar a VM. A cópia do Windows demora vários minutos.");
        _steps[0].State = StepState.Running;
        _currentStep = 1;
        TitleText.Text = "A criar a VM… (passo 1 de 5)";
    }

    private void OnRunnerEvent(RunnerEvent runnerEvent)
    {
        switch (runnerEvent)
        {
            case LogEvent log:
                AppendLog(log.Line);
                break;

            case StepEvent step when step.Step >= 1 && step.Step <= _steps.Count:
                _currentStep = step.Step;
                for (var i = 0; i < _steps.Count; i++)
                {
                    if (i < step.Step - 1)
                    {
                        _steps[i].State = StepState.Done;
                        _steps[i].Detail = "";
                    }
                    else if (i == step.Step - 1)
                    {
                        _steps[i].State = StepState.Running;
                    }
                }
                ProgressBar.IsIndeterminate = true;
                ProgressHint.Text = step.Step switch
                {
                    3 => "A copiar o Windows para o disco. Demora vários minutos.",
                    5 => "A iniciar a VM…",
                    _ => ""
                };
                TitleText.Text = $"A criar a VM… (passo {step.Step} de {_steps.Count})";
                break;

            case DetailEvent detail when _currentStep >= 1 && _currentStep <= _steps.Count:
                _steps[_currentStep - 1].Detail = detail.Text;
                ProgressBar.IsIndeterminate = true;
                break;
        }
    }

    private void ShowSuccess(VmOptions options)
    {
        foreach (var step in _steps)
        {
            step.State = StepState.Done;
            step.Detail = "";
        }
        ProgressBar.Visibility = Visibility.Collapsed;
        ProgressHint.Text = "";
        var credentialsNote = options.SaveCredentials && CredentialStore.Exists(options.Name)
            ? " As credenciais ficaram guardadas: vê-as em Máquinas, no botão «Credenciais»."
            : " As credenciais não foram guardadas, por isso guarda a palavra-passe num sítio seguro.";
        ShowResult(InfoBarSeverity.Success, "VM criada",
            $"«{options.Name}» está a arrancar e entra sozinha com a conta «{options.UserName}». A primeira sessão mostra «A preparar o Windows». O Windows não fica ativado." + credentialsNote);
        OpenVmButton.Visibility = Visibility.Visible;
        FixSessionButton.Visibility = Visibility.Visible;
        FixSessionButton.IsEnabled = true;
        CreateButton.Content = "Criar outra VM";
        _lastSucceeded = true;
        AppendLog("Concluído.");
    }

    /// <summary>
    /// Se a sessão avançada recusar a entrada («tem de ter o direito de iniciar sessão através dos
    /// Serviços de Ambiente Remoto»), mete a conta nos grupos certos com a VM desligada e volta a ligá-la.
    /// </summary>
    private async void FixSessionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_running || _fixing || _lastOptions is null)
            return;

        var options = _lastOptions;
        var name = _lastVmName;
        var confirm = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = "Corrigir a sessão avançada",
            Content = $"A VM «{name}» vai ser desligada, a conta «{options.UserName}» passa a ser administradora e a VM volta a ligar-se. " +
                      "Demora cerca de um a dois minutos. Guarda o que tiveres aberto na VM.",
            PrimaryButtonText = "Corrigir",
            CloseButtonText = "Cancelar",
            DefaultButton = ContentDialogButton.Primary
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary)
            return;

        _fixing = true;
        SetNavigationLocked(true);
        FixSessionButton.IsEnabled = false;
        CreateButton.IsEnabled = false;
        OpenVmButton.IsEnabled = false;
        TitleText.Text = "A corrigir a sessão avançada…";
        ProgressBar.IsIndeterminate = true;
        ProgressBar.Visibility = Visibility.Visible;
        ProgressHint.Text = "A VM é desligada, corrigida e ligada outra vez. Não feches a aplicação.";
        ShowResult(InfoBarSeverity.Informational, "A corrigir a sessão avançada…",
            $"A conta «{options.UserName}» está a ser posta nos Administradores e no Ambiente de Trabalho Remoto.");
        AppendLog($"A corrigir a sessão avançada da VM «{name}»…");

        RunResult? result = null;
        string? failure = null;
        try
        {
            var progress = new Progress<RunnerEvent>(OnRunnerEvent);
            result = await Task.Run(() => new VmRunner().FixSessionAsync(name, options.UserName, options.Password, progress));
        }
        catch (Exception ex)
        {
            failure = ex.Message;
        }

        _fixing = false;
        SetNavigationLocked(_running);
        ProgressBar.Visibility = Visibility.Collapsed;
        ProgressHint.Text = "";
        TitleText.Text = "Criar VM Windows";
        FixSessionButton.IsEnabled = true;
        OpenVmButton.IsEnabled = true;
        CreateButton.IsEnabled = _hyperVOk;

        if (failure is null && result!.ExitCode == 0)
        {
            ShowResult(InfoBarSeverity.Success, "Sessão avançada corrigida",
                $"A conta «{options.UserName}» já pode entrar. Fecha a janela da VM, carrega em «Abrir ligação à VM» e entra com a palavra-passe da conta.");
            AppendLog("Sessão avançada corrigida.");
        }
        else if (failure is null && result!.Notice is not null)
        {
            // A correção ficou escrita; só falta memória para ligar a VM.
            ShowNotice(result.Notice, name);
            FixSessionButton.Visibility = Visibility.Visible;
        }
        else
        {
            ShowResult(InfoBarSeverity.Error, "Não consegui corrigir a sessão avançada",
                failure ?? LastMeaningfulLine() ?? "A correção falhou.");
            LogExpander.IsExpanded = true;
            AppendLog("A correção falhou.");
        }

        if (_closeAfterRun)
            Close();
    }

    /// <summary>LABWIN10 passa a LABWIN11, para a nova VM não chocar com a que acabou de ser criada.</summary>
    private static string NextName(string name)
    {
        var end = name.Length;
        var start = end;
        while (start > 0 && char.IsDigit(name[start - 1]))
            start--;
        if (start == end)
            return name + "2";
        var digits = name[start..end];
        var next = (long.Parse(digits, CultureInfo.InvariantCulture) + 1).ToString(CultureInfo.InvariantCulture);
        return name[..start] + next.PadLeft(digits.Length, '0');
    }

    private void ShowCancelled()
    {
        foreach (var step in _steps)
        {
            step.State = StepState.Pending;
            step.Detail = "";
        }
        ProgressBar.Visibility = Visibility.Collapsed;
        ProgressHint.Text = "";
        ShowResult(InfoBarSeverity.Informational, "Criação cancelada", "O que foi criado nesta execução foi removido.");
        CreateButton.Content = "Editar e tentar outra vez";
        AppendLog("Cancelado.");
    }

    /// <summary>Problemas previstos pelo script: explicados em português, sem parecerem uma falha inesperada.</summary>
    private void ShowNotice(RunNotice notice, string? createdVm)
    {
        CreateButton.Content = "Editar e tentar outra vez";
        MarkCurrentStepFailed();
        // Faltou memória depois de a VM estar criada: não se recria, só se tenta arrancar.
        if (notice.Kind == "MEMORIA" && createdVm is not null)
            OfferResume(createdVm);
        var (severity, title) = notice.Kind switch
        {
            "ESPACO" => (InfoBarSeverity.Warning, "Não há espaço livre suficiente"),
            "INTEGRIDADE" => (InfoBarSeverity.Error, "A verificação de integridade falhou"),
            _ => (InfoBarSeverity.Warning, "Não há memória livre suficiente")
        };
        ShowResult(severity, title, notice.Message);
        AppendLog(notice.Message);
    }

    private void ShowFailure(string message)
    {
        CreateButton.Content = "Editar e tentar outra vez";
        MarkCurrentStepFailed();
        ShowResult(InfoBarSeverity.Error, "A criação falhou", message);
        LogExpander.IsExpanded = true;
        AppendLog("A criação falhou.");
    }

    private void MarkCurrentStepFailed()
    {
        if (_currentStep >= 1 && _currentStep <= _steps.Count)
        {
            _steps[_currentStep - 1].State = StepState.Error;
            _steps[_currentStep - 1].Detail = "";
        }
        ProgressBar.Visibility = Visibility.Collapsed;
        ProgressHint.Text = "";
    }

    private void ShowResult(InfoBarSeverity severity, string title, string message)
    {
        ResultBar.Severity = severity;
        ResultBar.Title = title;
        ResultBar.Message = message;
        ResultBar.IsOpen = true;
        // Em janelas baixas o resultado ficava abaixo da dobra; traz-o para a vista.
        DispatcherQueue.TryEnqueue(() => ResultBar.StartBringIntoView());
    }

    private string? LastMeaningfulLine()
    {
        return _log.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .LastOrDefault(line => line.Length > 0);
    }

    // ----- Registo -----

    private void AppendLog(string line)
    {
        // A palavra-passe aparece no resumo final do script; não a mostrar no ecrã nem nos ficheiros guardados.
        if (line.StartsWith("Palavra-passe:", StringComparison.Ordinal))
            line = "Palavra-passe: ••••••••";

        _log.AppendLine(line);
        LogText.Text = _log.ToString();
        if (LogExpander.IsExpanded)
        {
            LogScroller.UpdateLayout();
            LogScroller.ChangeView(null, LogScroller.ScrollableHeight, null);
        }
    }

    private void CopyLogButton_Click(object sender, RoutedEventArgs e)
    {
        var package = new DataPackage();
        package.SetText(_log.ToString());
        Clipboard.SetContent(package);
    }

    private void SaveLogButton_Click(object sender, RoutedEventArgs e)
    {
        var file = NativeDialogs.SaveFile(_hwnd, "Guardar o registo", "Texto (*.txt)\0*.txt\0",
            $"criar-vm-{DateTime.Now:yyyyMMdd-HHmm}.txt");
        if (file is null)
            return;
        if (!Path.HasExtension(file))
            file += ".txt";
        File.WriteAllText(file, _log.ToString(), new UTF8Encoding(false));
    }

    private void OpenVmButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var start = new ProcessStartInfo("vmconnect.exe") { UseShellExecute = false };
            start.ArgumentList.Add("localhost");
            start.ArgumentList.Add(_lastVmName);
            Process.Start(start);
        }
        catch (Exception ex)
        {
            ShowResult(InfoBarSeverity.Warning, "Não consegui abrir a ligação", ex.Message);
        }
    }

    // ----- Catálogo e máquinas -----

    private void Nav_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_navLock || !_ready)
            return;
        if (args.SelectedItem is not NavigationViewItem item || item.Tag is not string tag)
            return;

        if (_running || _fixing)
        {
            _navLock = true;
            sender.SelectedItem = CreateNav;
            _navLock = false;
            return;
        }

        switch (tag)
        {
            case "catalog":
                ShowCatalog();
                break;
            case "machines":
                ShowMachines();
                _ = RefreshVmsAsync();
                break;
            default:
                ShowCreate();
                break;
        }
    }

    private void ShowCreate()
    {
        CatalogPage.Visibility = Visibility.Collapsed;
        MachinesPage.Visibility = Visibility.Collapsed;
        CreatePage.Visibility = Visibility.Visible;
        TitleText.Text = "Criar VM Windows";
    }

    private void ShowCatalog()
    {
        CatalogPage.Visibility = Visibility.Visible;
        MachinesPage.Visibility = Visibility.Collapsed;
        CreatePage.Visibility = Visibility.Collapsed;
        TitleText.Text = "Descarregar Windows";
    }

    private void ShowMachines()
    {
        CatalogPage.Visibility = Visibility.Collapsed;
        MachinesPage.Visibility = Visibility.Visible;
        CreatePage.Visibility = Visibility.Collapsed;
        TitleText.Text = "Máquinas virtuais";
    }

    private void GoToCatalog_Click(object sender, RoutedEventArgs e)
    {
        if (_running || _fixing)
            return;
        Nav.SelectedItem = CatalogNav;
    }

    private void GoToCreate_Click(object sender, RoutedEventArgs e)
    {
        if (_running || _fixing)
            return;
        Nav.SelectedItem = CreateNav;
    }

    private async Task RefreshIsoLibraryAsync(string? selectPath = null)
    {
        var (files, error) = await VmRunner.ListIsosAsync();
        if (error is not null)
        {
            ShowCatalogBar(InfoBarSeverity.Warning, "Não consegui ler as imagens descarregadas", error);
        }
        else
        {
            _library = files;
            CatalogBar.IsOpen = false;
        }

        foreach (var entry in _catalog)
        {
            if (entry.IsDownloading)
                continue;
            entry.SetDownloads(files.Where(candidate => WindowsCatalog.MatchProduct(candidate.Name)?.Id == entry.Product.Id));
        }

        await RefreshIsoChoicesAsync(selectPath);
    }

    /// <summary>Mostra uma mensagem na página do catálogo. Com <paramref name="offerCreate"/> junta o botão «Criar VM».</summary>
    private void ShowCatalogBar(InfoBarSeverity severity, string title, string message, bool offerCreate = false)
    {
        CatalogBar.Severity = severity;
        CatalogBar.Title = title;
        CatalogBar.Message = message;
        CatalogBarAction.Visibility = offerCreate ? Visibility.Visible : Visibility.Collapsed;
        CatalogBar.IsOpen = true;
    }

    private Task RefreshIsoChoicesAsync(string? selectPath = null)
    {
        var selected = selectPath
            ?? (IsoBox.SelectedItem as IsoChoice)?.Path
            ?? _browsedIso;
        var choices = new List<IsoChoice>();

        foreach (var file in _library)
        {
            var product = WindowsCatalog.MatchProduct(file.Name);
            var edition = WindowsCatalog.MatchEdition(file.Name);
            var ready = file.Bytes > (edition is null ? 4L : 2L) * 1024 * 1024 * 1024;
            if (!ready)
                continue;
            choices.Add(new IsoChoice
            {
                Label = edition is null || product is null ? file.Name : $"{product.Heading} · {edition.Label}",
                Path = file.FullPath,
                Bytes = file.Bytes,
                Product = product,
                EditionName = edition?.ImageName
            });
        }

        if (_browsedIso is not null && File.Exists(_browsedIso)
            && choices.All(choice => !string.Equals(choice.Path, _browsedIso, StringComparison.OrdinalIgnoreCase)))
        {
            var browsedName = Path.GetFileName(_browsedIso);
            var browsedEdition = WindowsCatalog.MatchEdition(browsedName);
            choices.Add(new IsoChoice
            {
                Label = browsedName,
                Path = _browsedIso,
                Bytes = new FileInfo(_browsedIso).Length,
                Product = WindowsCatalog.MatchProduct(browsedName),
                EditionName = browsedEdition?.ImageName
            });
        }

        var match = selected is null
            ? null
            : choices.FirstOrDefault(choice => string.Equals(choice.Path, selected, StringComparison.OrdinalIgnoreCase));

        // Sem escolha anterior (por exemplo, ao abrir a aplicação), usa a primeira imagem que já está no disco
        // em vez de mostrar «Nenhum Windows descarregado» com imagens na lista.
        var hasImages = choices.Count > 0;
        match ??= choices.FirstOrDefault();

        IsoBox.PlaceholderText = hasImages ? "Escolhe um Windows" : "Nenhum Windows descarregado";
        IsoBox.IsEnabled = hasImages;
        CatalogLink.Visibility = hasImages ? Visibility.Visible : Visibility.Collapsed;
        NoImageBar.IsOpen = !hasImages && _downloadCts is null;

        _isoLock = true;
        IsoBox.ItemsSource = choices;
        IsoBox.SelectedItem = match;
        _isoLock = false;
        if (match is not null)
            ApplyIsoChoice(match);
        else
            ClearIsoChoice();
        return Task.CompletedTask;
    }

    private async void CatalogAction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id })
            return;
        var entry = _catalog.FirstOrDefault(candidate => candidate.Product.Id == id);
        if (entry is null || _running || _fixing)
            return;

        if (entry.IsDownloading)
        {
            _downloadCts?.Cancel();
            return;
        }

        if (_downloadCts is not null || !entry.CanDownload)
            return;

        var present = entry.Files.Where(file => file.IsReady).Select(file => file.Edition?.Id).ToList();
        var edition = await ChooseEditionAsync(entry.Product, present);
        if (edition is null)
            return;
        await DownloadIsoAsync(entry, edition);
    }

    private async void CatalogDelete_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id })
            return;
        var entry = _catalog.FirstOrDefault(candidate => candidate.Product.Id == id);
        if (entry is null || _running || _fixing || entry.IsDownloading || _downloadCts is not null)
            return;
        await DeleteDownloadedIsoAsync(entry);
    }

    private async Task<DownloadableEdition?> ChooseEditionAsync(WindowsProduct product, IReadOnlyList<string?> present)
    {
        var pending = product.DownloadEditions.Where(edition => !present.Contains(edition.Id)).ToList();
        if (pending.Count == 0)
            return null;

        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock
        {
            Text = "A descarga guarda só esta edição. Home e Pro ficam em ficheiros separados. " +
                   "Durante a descarga são precisos cerca de 16 GB livres na unidade onde as imagens ficam guardadas.",
            TextWrapping = TextWrapping.Wrap
        });
        var radios = new List<RadioButton>();
        foreach (var edition in pending)
        {
            var radio = new RadioButton
            {
                Content = edition.Label,
                Tag = edition,
                GroupName = "edition",
                IsChecked = radios.Count == 0
            };
            radios.Add(radio);
            panel.Children.Add(radio);
        }

        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = $"Descarregar {product.Heading}",
            Content = panel,
            PrimaryButtonText = "Descarregar",
            CloseButtonText = "Cancelar",
            DefaultButton = ContentDialogButton.Primary
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return null;
        return radios.FirstOrDefault(radio => radio.IsChecked == true)?.Tag as DownloadableEdition;
    }

    private async Task DownloadIsoAsync(CatalogEntry entry, DownloadableEdition edition)
    {
        _downloadCts = new CancellationTokenSource();
        var cancel = _downloadCts.Token;
        entry.BeginDownload();
        CatalogBar.IsOpen = false;
        foreach (var other in _catalog)
            other.IsActionEnabled = other == entry;

        // Quem voltar à página Criar vê porque ainda não há imagem, e que ela aparece sozinha quando terminar.
        NoImageBar.IsOpen = false;
        DownloadBar.Title = $"A descarregar {entry.Heading} {edition.Label}";
        DownloadBar.Message = "A descarga continua no catálogo. Quando terminar, a imagem fica logo disponível aqui.";
        DownloadBar.IsOpen = true;

        RunResult? result = null;
        string? failure = null;
        try
        {
            var progress = new Progress<RunnerEvent>(runnerEvent =>
            {
                if (runnerEvent is DownloadEvent download)
                    entry.ReportProgress(download.Percent, download.DoneMb, download.TotalMb);
                else if (runnerEvent is DetailEvent detail)
                    entry.ReportDetail(detail.Text);
                else if (runnerEvent is LogEvent log && IsDownloadStatusLine(log.Line))
                    entry.ReportDetail(log.Line);
            });
            result = await new VmRunner().DownloadAsync(entry.Product, edition, progress, cancel);
        }
        catch (Exception ex)
        {
            failure = ex.Message;
        }

        entry.EndDownload();
        foreach (var other in _catalog)
            other.IsActionEnabled = true;
        _downloadCts.Dispose();
        _downloadCts = null;
        DownloadBar.IsOpen = false;
        await RefreshIsoLibraryAsync();

        var succeeded = !cancel.IsCancellationRequested && failure is null && result is { ExitCode: 0 };
        if (succeeded)
        {
            var created = _library.FirstOrDefault(file =>
                string.Equals(file.Name, WindowsCatalog.ImageFileName(entry.Product, edition), StringComparison.OrdinalIgnoreCase));
            await RefreshIsoChoicesAsync(created?.FullPath);
        }

        if (cancel.IsCancellationRequested)
        {
            ShowCatalogBar(InfoBarSeverity.Informational, "Descarga cancelada", $"O {entry.Heading} não ficou guardado.");
        }
        else if (failure is not null || result is { ExitCode: not 0 })
        {
            var notice = result?.Notice?.Message;
            ShowCatalogBar(InfoBarSeverity.Error, "A descarga falhou", notice ?? failure ?? "Não consegui descarregar o Windows.");
        }
        else if (succeeded)
        {
            ShowCatalogBar(InfoBarSeverity.Success, $"{entry.Heading} {edition.Label} pronto",
                "A imagem ficou guardada e já está escolhida no formulário de criação.", offerCreate: true);
        }

        if (_closeAfterRun)
            Close();
    }

    private async Task DeleteDownloadedIsoAsync(CatalogEntry entry)
    {
        var files = entry.Files.ToList();
        if (files.Count == 0)
            return;

        LibraryImage? target = files[0];
        if (files.Count > 1)
        {
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(new TextBlock
            {
                Text = "Escolhe a edição a apagar do disco.",
                TextWrapping = TextWrapping.Wrap
            });
            var radios = new List<RadioButton>();
            foreach (var file in files)
            {
                var radio = new RadioButton
                {
                    Content = file.Edition?.Label ?? file.Name,
                    Tag = file,
                    GroupName = "delete",
                    IsChecked = radios.Count == 0
                };
                radios.Add(radio);
                panel.Children.Add(radio);
            }
            var pick = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                Title = $"Eliminar {entry.Heading}",
                Content = panel,
                PrimaryButtonText = "Eliminar",
                CloseButtonText = "Cancelar",
                DefaultButton = ContentDialogButton.Close
            };
            if (await pick.ShowAsync() != ContentDialogResult.Primary)
                return;
            target = radios.FirstOrDefault(radio => radio.IsChecked == true)?.Tag as LibraryImage;
        }
        else
        {
            var label = target.Edition?.Label ?? "o ficheiro";
            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                Title = $"Eliminar {entry.Heading} {label}",
                Content = "O ficheiro é apagado do disco. Para voltares a usá-lo numa VM, tens de o descarregar outra vez.",
                PrimaryButtonText = "Eliminar",
                CloseButtonText = "Cancelar",
                DefaultButton = ContentDialogButton.Close
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary)
                return;
        }

        if (target is null)
            return;
        var error = await VmRunner.DeleteIsoAsync(target.Path);
        await RefreshIsoLibraryAsync();
        if (error is not null)
            ShowCatalogBar(InfoBarSeverity.Error, "Não consegui eliminar a imagem", error);
    }

    /// <summary>
    /// Mensagens do script que dizem em que fase está a descarga (procurar a compilação, preparar partes).
    /// As linhas do wimlib, com percentagens a toda a hora, ficam de fora para o estado não piscar.
    /// </summary>
    private static bool IsDownloadStatusLine(string line) =>
        line.Length <= 100
        && (line.StartsWith("A procurar", StringComparison.Ordinal)
            || line.StartsWith("A preparar", StringComparison.Ordinal)
            || line.StartsWith("A obter", StringComparison.Ordinal)
            || line.StartsWith("Compilação", StringComparison.Ordinal));

    private async void RefreshVms_Click(object sender, RoutedEventArgs e) => await RefreshVmsAsync();

    private async Task RefreshVmsAsync()
    {
        if (_machinesBusy)
            return;
        _machinesBusy = true;
        MachinesRing.IsActive = true;
        MachinesRing.Visibility = Visibility.Visible;
        VmList.IsEnabled = false;
        MachinesBar.IsOpen = false;

        var (vms, error) = await VmRunner.ListVmsAsync();

        _machinesBusy = false;
        MachinesRing.IsActive = false;
        MachinesRing.Visibility = Visibility.Collapsed;
        VmList.IsEnabled = true;

        if (error is not null)
        {
            VmList.ItemsSource = null;
            MachinesEmpty.Visibility = Visibility.Collapsed;
            MachinesBar.Severity = InfoBarSeverity.Warning;
            MachinesBar.Title = "Não consegui ler as máquinas";
            MachinesBar.Message = error;
            MachinesBar.IsOpen = true;
            MachinesHint.Text = "Confirma que o Hyper-V está ativo e que a aplicação está a correr como administrador.";
            return;
        }

        foreach (var vm in vms)
            vm.CredentialUser = CredentialStore.UserName(vm.Name);

        VmList.ItemsSource = vms;
        MachinesEmpty.Visibility = vms.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        MachinesHint.Text = vms.Count switch
        {
            0 => "As VMs que estão neste Hyper-V. Iniciar abre também a ligação.",
            1 => "1 máquina neste Hyper-V. Iniciar abre também a ligação.",
            _ => $"{vms.Count} máquinas neste Hyper-V. Iniciar abre também a ligação."
        };
    }

    private async void StartVm_Click(object sender, RoutedEventArgs e) =>
        await RunVmActionAsync(sender, "start", "Não consegui iniciar a VM");

    private async void StopVm_Click(object sender, RoutedEventArgs e) =>
        await RunVmActionAsync(sender, "stop", "Não consegui desligar a VM");

    private async void ConnectVm_Click(object sender, RoutedEventArgs e) =>
        await RunVmActionAsync(sender, "connect", "Não consegui abrir a ligação");

    /// <summary>
    /// Mostra a conta guardada para a VM (com a palavra-passe escondida até ser pedida) e deixa copiá-la ou esquecê-la.
    /// Se não houver nada guardado, deixa guardar uma conta, por exemplo de uma VM criada fora desta aplicação.
    /// </summary>
    private async void Credentials_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string name } || _machinesBusy)
            return;

        var known = CredentialStore.Exists(name);
        if (known && CredentialStore.TryRead(name, out var saved) && saved is not null)
            await ShowSavedCredentialAsync(saved);
        else
            await AskCredentialAsync(name, unreadable: known);
    }

    private async Task ShowSavedCredentialAsync(SavedCredential saved)
    {
        var userBox = new TextBox { Header = "Utilizador", Text = saved.UserName, IsReadOnly = true };
        var passwordBox = new PasswordBox
        {
            Header = "Palavra-passe",
            Password = saved.Password,
            PasswordRevealMode = PasswordRevealMode.Peek
        };

        var panel = new StackPanel { Spacing = 12, MinWidth = 380 };
        panel.Children.Add(CopyRow(userBox, "Copiar utilizador", saved.UserName));
        panel.Children.Add(CopyRow(passwordBox, "Copiar palavra-passe", saved.Password));
        panel.Children.Add(new TextBlock
        {
            Text = "Estão guardadas só neste PC, com a palavra-passe cifrada para a tua conta do Windows.",
            Style = (Style)Application.Current.Resources["FieldHint"]
        });

        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = $"Credenciais de «{saved.VmName}»",
            Content = panel,
            SecondaryButtonText = "Esquecer credenciais",
            CloseButtonText = "Fechar",
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Secondary)
            return;

        CredentialStore.Forget(saved.VmName);
        await RefreshVmsAsync();
        MachinesBar.Severity = InfoBarSeverity.Informational;
        MachinesBar.Title = "Credenciais esquecidas";
        MachinesBar.Message = $"O gestor já não guarda a conta de «{saved.VmName}». A VM não foi alterada.";
        MachinesBar.IsOpen = true;
    }

    private static Grid CopyRow(Control field, string copyLabel, string text)
    {
        var copy = new Button
        {
            Content = new FontIcon { Glyph = "\uE8C8", FontSize = 14 },
            VerticalAlignment = VerticalAlignment.Bottom
        };
        ToolTipService.SetToolTip(copy, copyLabel);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(copy, copyLabel);
        copy.Click += (_, _) =>
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
        };

        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(field);
        Grid.SetColumn(copy, 1);
        row.Children.Add(copy);
        return row;
    }

    private async Task AskCredentialAsync(string name, bool unreadable)
    {
        var userBox = new TextBox { Header = "Utilizador" };
        var passwordBox = new PasswordBox { Header = "Palavra-passe", PasswordRevealMode = PasswordRevealMode.Peek };
        var error = new TextBlock
        {
            Text = "Indica o utilizador e a palavra-passe.",
            Style = (Style)Application.Current.Resources["FieldError"]
        };

        var panel = new StackPanel { Spacing = 12, MinWidth = 380 };
        panel.Children.Add(new TextBlock
        {
            Text = unreadable
                ? "Há uma conta guardada, mas foi guardada por outro utilizador do Windows e não a consigo ler. Guarda outra para substituir."
                : "Ainda não há credenciais guardadas para esta VM. Guarda a conta da VM para a veres aqui mais tarde.",
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(userBox);
        panel.Children.Add(passwordBox);
        panel.Children.Add(error);

        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = $"Credenciais de «{name}»",
            Content = panel,
            PrimaryButtonText = "Guardar",
            CloseButtonText = "Cancelar",
            DefaultButton = ContentDialogButton.Primary
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (userBox.Text.Trim().Length == 0 || passwordBox.Password.Length == 0)
            {
                error.Visibility = Visibility.Visible;
                args.Cancel = true;
            }
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary)
            return;

        try
        {
            CredentialStore.Save(name, userBox.Text.Trim(), passwordBox.Password);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            MachinesBar.Severity = InfoBarSeverity.Error;
            MachinesBar.Title = "Não consegui guardar as credenciais";
            MachinesBar.Message = ex.Message;
            MachinesBar.IsOpen = true;
            return;
        }
        await RefreshVmsAsync();
    }

    private async void DeleteVm_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string name } || _machinesBusy)
            return;

        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = $"Eliminar «{name}»",
            Content = "A máquina deixa de existir no Hyper-V. Podes apagar também os discos virtuais dela. Esta ação não se desfaz.",
            PrimaryButtonText = "Eliminar só a VM",
            SecondaryButtonText = "Eliminar VM e discos",
            CloseButtonText = "Cancelar",
            DefaultButton = ContentDialogButton.Close
        };
        var choice = await dialog.ShowAsync();
        if (choice == ContentDialogResult.None)
            return;

        await RunVmActionAsync(name, "remove", "Não consegui eliminar a VM", choice == ContentDialogResult.Secondary);
    }

    private async Task RunVmActionAsync(object sender, string action, string errorTitle)
    {
        if (sender is Button { Tag: string name })
            await RunVmActionAsync(name, action, errorTitle, false);
    }

    private async Task RunVmActionAsync(string name, string action, string errorTitle, bool deleteDisks)
    {
        if (_machinesBusy)
            return;
        _machinesBusy = true;
        VmList.IsEnabled = false;
        MachinesBar.IsOpen = false;
        if (action == "stop")
            MachinesHint.Text = $"A desligar «{name}». O Windows da VM pode demorar um minuto a encerrar.";

        var error = await VmRunner.ManageVmAsync(name, action, deleteDisks);
        _machinesBusy = false;
        // A VM deixou de existir: as credenciais dela já não servem para nada.
        if (error is null && action == "remove")
            CredentialStore.Forget(name);
        await RefreshVmsAsync();
        if (error is not null)
        {
            MachinesBar.Severity = InfoBarSeverity.Error;
            MachinesBar.Title = errorTitle;
            MachinesBar.Message = error;
            MachinesBar.IsOpen = true;
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);
}
