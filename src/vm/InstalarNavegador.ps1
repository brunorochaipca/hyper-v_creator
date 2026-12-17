$ErrorActionPreference = "Continue"
$host.UI.RawUI.WindowTitle = "Instalar navegador"

$admin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $admin) {
    Start-Process -FilePath "powershell.exe" -Verb RunAs -ArgumentList "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "`"$PSCommandPath`""
    exit
}

$dir = Join-Path $env:SystemRoot "Setup\Scripts"
$log = Join-Path $dir "navegador.log"
function Write-Log([string]$Text) { Add-Content -LiteralPath $log -Value ("{0:s} {1}" -f (Get-Date), $Text) -ErrorAction SilentlyContinue }

$browsers = @(
    @{ Name = "Microsoft Edge"; Url = "https://go.microsoft.com/fwlink/?linkid=2109047&Channel=Stable&language=pt-pt"; File = "MicrosoftEdgeSetup.exe"; Args = "/silent /install";
       Exe = @("${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe", "$env:ProgramFiles\Microsoft\Edge\Application\msedge.exe");
       Dirs = @("${env:ProgramFiles(x86)}\Microsoft\Edge", "${env:ProgramFiles(x86)}\Microsoft\EdgeCore", "${env:ProgramFiles(x86)}\Microsoft\EdgeUpdate") },
    @{ Name = "Mozilla Firefox"; Url = "https://download.mozilla.org/?product=firefox-latest&os=win64&lang=pt-PT"; File = "FirefoxSetup.exe"; Args = "/S";
       Exe = @("$env:ProgramFiles\Mozilla Firefox\firefox.exe");
       Dirs = @("$env:ProgramFiles\Mozilla Firefox") }
)
function Test-Installed($Browser) { return @($Browser.Exe | Where-Object { Test-Path -LiteralPath $_ }).Count -gt 0 }

# Escreve numa linha que se vai atualizando (volta ao início com `r), para mostrar o andamento.
function Write-Status([string]$Text) { Write-Host ("`r" + $Text.PadRight(78)) -NoNewline }

# Descarrega com a percentagem e a velocidade a atualizar na mesma linha.
function Save-WithProgress([string]$Url, [string]$Path) {
    $request = [Net.HttpWebRequest]::Create($Url)
    $request.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)"
    $request.Timeout = 60000
    $request.ReadWriteTimeout = 60000
    $response = $request.GetResponse()
    try {
        $total = $response.ContentLength
        $stream = $response.GetResponseStream()
        $output = [IO.File]::Create($Path)
        try {
            $buffer = New-Object byte[] 262144
            $done = [long]0
            $clock = [Diagnostics.Stopwatch]::StartNew()
            $lastShown = -1
            while (($read = $stream.Read($buffer, 0, $buffer.Length)) -gt 0) {
                $output.Write($buffer, 0, $read)
                $done += $read
                if ($clock.ElapsedMilliseconds - $lastShown -ge 500) {
                    $lastShown = $clock.ElapsedMilliseconds
                    $speed = if ($clock.Elapsed.TotalSeconds -gt 0) { $done / $clock.Elapsed.TotalSeconds / 1MB } else { 0 }
                    if ($total -gt 0) { Write-Status ("  {0,3}%  {1:N1} de {2:N1} MB  ({3:N1} MB/s)" -f [int](100 * $done / $total), ($done / 1MB), ($total / 1MB), $speed) }
                    else { Write-Status ("  {0:N1} MB  ({1:N1} MB/s)" -f ($done / 1MB), $speed) }
                }
            }
            Write-Status ("  100%  {0:N1} MB descarregados." -f ($done / 1MB))
            Write-Host ""
        } finally { $output.Dispose() }
    } finally { $response.Close() }
}

# Tamanho, em MB, das pastas onde o instalador vai escrevendo os ficheiros.
function Get-FolderMb([string[]]$Folders) {
    $bytes = [long]0
    foreach ($folder in $Folders) {
        if (Test-Path -LiteralPath $folder) {
            $bytes += [long](Get-ChildItem -LiteralPath $folder -Recurse -File -Force -ErrorAction SilentlyContinue | Measure-Object -Property Length -Sum).Sum
        }
    }
    return [math]::Round($bytes / 1MB)
}

# Espera enquanto mostra o tempo decorrido e os MB já escritos pelo instalador.
function Wait-WithFeedback([string]$Label, [scriptblock]$StillWaiting, [int]$MaxSeconds, [string[]]$Folders) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ((& $StillWaiting) -and $clock.Elapsed.TotalSeconds -lt $MaxSeconds) {
        $mb = Get-FolderMb $Folders
        Write-Status ("  {0}  {1:mm\:ss}  ({2} MB já instalados)" -f $Label, $clock.Elapsed, $mb)
        Start-Sleep -Seconds 2
    }
    Write-Host ""
}

# Mostra onde a ligação falha: sem endereço/gateway, sem DNS ou sem saída para a Internet.
function Show-NetworkDiagnostics {
    Write-Host ""
    Write-Host "Diagnóstico da rede:"
    try {
        $config = @(Get-NetIPConfiguration | Where-Object { $_.IPv4DefaultGateway -and $_.NetAdapter.Status -eq "Up" })
        if ($config.Count -eq 0) { Write-Host "  - Nenhum adaptador com gateway. A VM não está ligada a nenhuma rede (confirma o comutador virtual no Hyper-V)." -ForegroundColor Yellow }
        foreach ($item in $config) {
            Write-Host "  - Adaptador $($item.InterfaceAlias): IP $($item.IPv4Address.IPAddress), gateway $($item.IPv4DefaultGateway.NextHop), DNS $((@($item.DNSServer.ServerAddresses) -join ', '))"
        }
    } catch { Write-Host "  - Não consegui ler a configuração de rede: $($_.Exception.Message)" }
    foreach ($name in "go.microsoft.com", "download.mozilla.org") {
        try { $ip = [Net.Dns]::GetHostAddresses($name)[0].IPAddressToString; Write-Host "  - DNS: $name -> $ip" }
        catch { Write-Host "  - DNS: não consegui resolver $name. Sem DNS a descarga não funciona." -ForegroundColor Yellow }
    }
    try {
        $client = New-Object Net.Sockets.TcpClient
        $connect = $client.BeginConnect("1.1.1.1", 443, $null, $null)
        if ($connect.AsyncWaitHandle.WaitOne(5000) -and $client.Connected) { Write-Host "  - Saída para a Internet (1.1.1.1:443): ok" }
        else { Write-Host "  - Saída para a Internet (1.1.1.1:443): sem resposta. O anfitrião pode estar a bloquear (VPN, firewall ou antivírus)." -ForegroundColor Yellow }
        $client.Close()
    } catch { Write-Host "  - Saída para a Internet: falhou ($($_.Exception.Message))" -ForegroundColor Yellow }
    $proxy = (Get-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings" -ErrorAction SilentlyContinue).ProxyServer
    if ($proxy) { Write-Host "  - Há um proxy configurado: $proxy" }
}

Clear-Host
Write-Host "Instalar um navegador"
Write-Host ""
for ($i = 0; $i -lt $browsers.Count; $i++) {
    $note = if (Test-Installed $browsers[$i]) { " (já instalado)" } else { "" }
    Write-Host "  [$($i + 1)] $($browsers[$i].Name)$note"
}
Write-Host "  [0] Sair"
Write-Host ""
$choice = Read-Host "Escolhe o navegador"
$index = 0
if (-not [int]::TryParse($choice, [ref]$index) -or $index -lt 1 -or $index -gt $browsers.Count) { exit 0 }
$browser = $browsers[$index - 1]

[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
try {
    $setup = Join-Path $env:TEMP $browser.File
    $ProgressPreference = "SilentlyContinue"
    $downloaded = $false
    for ($attempt = 1; $attempt -le 3 -and -not $downloaded; $attempt++) {
        Write-Host ""
        Write-Host "A descarregar o $($browser.Name) (tentativa $attempt de 3)..."
        Write-Log "A descarregar $($browser.Name) (tentativa $attempt)..."
        try {
            Save-WithProgress $browser.Url $setup
            $downloaded = $true
        } catch {
            Write-Log "Descarga falhou: $($_.Exception.Message)"
            Write-Host "Falhou: $($_.Exception.Message)" -ForegroundColor Yellow
            if ($attempt -lt 3) { Start-Sleep -Seconds 5 }
        }
    }
    if (-not $downloaded) {
        Show-NetworkDiagnostics
        throw "Não consegui descarregar o instalador."
    }

    Write-Host ""
    Write-Host "A instalar o $($browser.Name). Pode demorar alguns minutos..."
    $process = Start-Process -FilePath $setup -ArgumentList $browser.Args -PassThru
    Wait-WithFeedback "A executar o instalador" { -not $process.HasExited } 900 $browser.Dirs
    Write-Log "$($browser.Name): o instalador terminou com o código $($process.ExitCode)."
    Remove-Item -LiteralPath $setup -Force -ErrorAction SilentlyContinue
    if (-not (Test-Installed $browser)) {
        # O instalador do Edge acaba antes de o Edge estar pronto: ele continua a instalar em segundo plano.
        Write-Host "A concluir a instalação..."
        Wait-WithFeedback "A concluir" { -not (Test-Installed $browser) } 180 $browser.Dirs
    }
    if (-not (Test-Installed $browser)) { throw "O instalador terminou, mas o $($browser.Name) não ficou instalado." }

    Write-Log "$($browser.Name) instalado."
    Write-Host ""
    Write-Host "$($browser.Name) instalado. Já o podes abrir pelo menu Iniciar."
} catch {
    Write-Log "$($browser.Name) falhou: $($_.Exception.Message)"
    Write-Host ""
    Write-Host "Não foi possível instalar: $($_.Exception.Message)" -ForegroundColor Red
}
Write-Host ""
Read-Host "Carrega em Enter para fechar"
