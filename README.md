# Criar VM Windows

Aplicação para criar uma máquina virtual Hyper-V com o Windows 10 22H2 ou o Windows 11 26H2 já instalado. A VM arranca no ambiente de trabalho e entra com uma conta local, sem passar pelo instalador.

## Requisitos

- Windows com o Hyper-V ativo
- Permissão de administrador
- Cerca de 5 GB de RAM livre. Se não houver, a aplicação pede para libertar memória e não inicia a VM
- Espaço para a imagem do Windows (cerca de 16 GB livres durante a descarga) e para um disco dinâmico de 100 GB

## Instalar

Não é necessária a instalação deste software. No entanto, se o pretender, basta correr o ficheiro `instalar.ps1` a partir do menu de contexto (lado direito do rato) do Windows 11:

> Run with Powershell

Em alternativa, use a consola do Powershell.

O script descarrega o `.zip` da última release, gera um MSIX assinado com um certificado desta máquina e abre-o. Fora de um clone do Git, vai buscar ao repositório o `packaging\empacotar.ps1` e o manifesto de cada vez que corre, para não gerar o pacote com os de uma versão antiga; num clone usa os que lá estão. O `.msix` e o `.cer` ficam em `packaging\` e o Git ignora-os. Se faltarem o [Trust My Msix](https://github.com/Chill-Astro/Trust-My-Msix), o Windows SDK ou o App Installer, abre uma janela do PowerShell que os instala com o winget.

O Trust My Msix pede administrador e mete o certificado nas autoridades de raiz fidedignas. A aplicação continua a pedir administrador, porque cria a VM no Hyper-V. A chave privada fica em `packaging\certs` e não entra no Git.

## Utilizar

1. Extrai a pasta publicada (ou o zip da release). `CriarVmWindows.exe` e `win10vm.ps1` têm de ficar na mesma pasta.
2. Abre o executável. O Windows pede permissão de administrador.
3. Na página **Catálogo**, descarrega o Windows em português de Portugal (Home ou Pro). A descarga mostra a percentagem e, depois, a fase em que a imagem é montada; quando termina, a barra do catálogo tem o botão **Criar VM**. Em alternativa, na página **Criar**, **Procurar no PC…** usa um `.iso`, `.esd` ou `.wim` que já tenhas.
4. Na página **Criar**, a caixa **Imagem do Windows** mostra a imagem escolhida, com a edição, o ficheiro e o tamanho. A edição só se escolhe quando o ficheiro tem várias (um ISO próprio, lido do próprio ficheiro). Se ainda não há nenhuma imagem, a caixa avisa e leva ao catálogo.
5. Indica o nome da VM, o utilizador e a palavra-passe, e carrega em **Criar a VM**.
6. Acompanha os cinco passos. Podes cancelar a qualquer momento: o que foi criado nessa execução (VM e disco) é removido.

Antes de descarregar ou copiar o que for, o script confirma que o Hyper-V responde, que há memória livre e que as unidades envolvidas têm espaço (cerca de 20 GB para o Windows e 16 GB para a descarga). As partes descarregadas pelo catálogo são verificadas uma a uma contra o SHA-1 publicado. Se escolheres um ficheiro com **Procurar no PC…**, aparece em Opções avançadas o campo **SHA-256 esperado do ficheiro**: se o indicares, a criação pára caso o ficheiro não coincida.

A cópia do Windows demora vários minutos. A primeira sessão mostra "A preparar o Windows" e entra sozinha. As imagens do catálogo vêm sem o Edge, por isso o ambiente de trabalho da VM traz o atalho **Instalar navegador**. Ao abri-lo (pede administrador), escolhes o Microsoft Edge ou o Mozilla Firefox e ele descarrega e instala o que escolheres. A VM precisa de rede; o registo fica em `C:\Windows\Setup\Scripts\navegador.log`, dentro da VM. O Windows não fica ativado. No fim, **Abrir ligação à VM** abre a consola da VM e, em **Detalhes**, podes copiar ou guardar o registo (a palavra-passe não aparece nele).

**Credenciais guardadas.** Por omissão, a aplicação guarda o utilizador e a palavra-passe escolhidos ao criar a VM (a caixa «Guardar estas credenciais no gestor de VMs», em Conta local). Mais tarde, na página **Máquinas**, o botão **Credenciais** mostra a conta, deixa copiar o utilizador e a palavra-passe e permite esquecê-las. Para uma VM sem credenciais guardadas (por exemplo, criada fora da aplicação) o mesmo botão deixa guardar uma conta. Desmarca a caixa se não queres que fiquem guardadas. O ficheiro é `%LocalAppData%\CriarVmWindows\credentials.json` e a palavra-passe fica cifrada com o DPAPI para a tua conta do Windows, por isso outro utilizador ou outro PC que copie o ficheiro não a consegue ler. Ao eliminar uma VM em Máquinas, as credenciais dela são esquecidas. A aplicação não confirma, depois, se a palavra-passe guardada continua a ser a da VM: se a alterares dentro do Windows, volta a guardá-la.

Se a sessão avançada recusar a entrada («tem de ter o direito de iniciar sessão através dos Serviços de Ambiente Remoto»), carrega em **Corrigir Sessão Avançada**, no canto esquerdo do rodapé, quando a VM acabar de ser criada. A VM é desligada, a conta é posta nos Administradores e no Ambiente de Trabalho Remoto, e a VM volta a ligar-se (cerca de um a dois minutos). Se o nome da conta for igual ao da VM, o computador chama-se `NOME-PC`, porque com o mesmo nome o Windows não aceita a conta nos Administradores.

Por omissão a VM chama-se `LABWIN10`, usa a edição Windows 10 Pro, a conta `Lab` com a palavra-passe `Lab12345`, 4 GB de memória (até 8 GB), 4 processadores, disco de 100 GB e o comutador **Default Switch**. Tudo isto se altera em **Opções avançadas** (memória, processadores, disco, comutador, geração e pasta dos discos).

## Compilar

A interface é uma aplicação WinUI 3 (Windows App SDK) em .NET 10. É preciso o SDK .NET 10. A publicação gera uma pasta autónoma (o WinUI 3 não suporta ficheiro único) e já copia o `win10vm.ps1` para lá. O código fica em `src`: a interface em `src\CriarVmWindows` e o script em `src\win10vm.ps1`.

```powershell
dotnet publish src\CriarVmWindows\CriarVmWindows.csproj -c Release -p:Platform=x64 -o publish
```

