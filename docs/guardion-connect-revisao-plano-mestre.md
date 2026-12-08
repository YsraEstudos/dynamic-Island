# Guardion Connect — revisão do plano-mestre contra o código real

**Base conferida:** HEAD `4735b8b` ("Release v0.4.43", 18/11/2026), Dynamic Island `0.4.43`, SysGuard `1.1.3`,
SDK .NET `10.0.404`, 885 arquivos rastreados no git, árvore de trabalho com 3 arquivos modificados
(`src/Island.App/App.xaml.cs`, `src/Island.App/Composition/ServiceRegistration.cs`,
`src/Island.Windows/Phone/FcmPhoneBlockNotifier.cs`) e 7 não rastreados (Phone token sync).
Suíte do SysGuard executada nesta revisão: **211 passaram, 0 falharam**.

**Revisado:** `C:\Users\israe\Downloads\Guardion-Connect-plano-mestre.md` (199 linhas).
**Escopo desta revisão:** conferir as afirmações do plano contra o código que existe hoje e apontar o que
impede ou encarece a implementação. Não revisei os links externos da seção 3 nem comportamento em aparelho
Android real (ver seção 6).

---

## Veredito em uma página

O documento é bom: as decisões da seção 4 são tecnicamente corretas, os limites honestos da seção 10 são
raros em plano assim, e a tabela da seção 2 descreve com precisão o que existe — **12 de 12 linhas batem
com o código**, sendo 2 que precisam de ajuste fino (clipboard e modos do `Program.cs`).

O problema não está na descrição dos arquivos, e sim em **sete premissas que o código desmente**:

1. **A prévia da seção 11 não existe** neste checkout nem em `Downloads`. Não há `--connect-preview`,
   nem pasta `Connect/`, nem `.patch` em lugar nenhum. A Fase 0 não pode contar com ela.
2. **Existem fontes Android no repositório** (`docs/redteam/patches/{android,android-codigo,guardian}`),
   em Kotlin, pacote `com.example.focusapp`, `minSdk 30`, `targetSdk 35`, `compileSdk 36`. O plano manda
   "inspecionar o repo Android antes da implementação" como se ele não estivesse aqui — está.
3. **O clipboard compartilhado não sai como "módulo mínimo"**: os TFMs não conversam
   (`net10.0-windows` × `net10.0-windows10.0.19041.0` → NU1201) e o `Island.Core` arrasta
   Magick.NET (nativo x64), PDFsharp e Pkcs para dentro do `SysGuard.exe`.
4. **Firewall e autostart exigem elevação** que o agente não tem: a regra inbound tem que nascer no
   instalador (que já é elevado) e o autostart do Connect tem que ser HKCU, não HKLM.
5. **O `SysGuard.exe` é o próprio atualizador do bloqueador**: toda build nova de Connect dispara o
   prompt de "atualizar/reparar" e reinício dos dois serviços — e o `release.ps1` não publica SysGuard.
6. **O IPC existente não tem limite de mensagem nem verificação de SID do chamador**; copiar o padrão
   para o Connect herda um DoS de memória no processo SYSTEM.
7. **O pipeline de testes pode dar verde falso**: os testes de clipboard voltam cedo quando o clipboard
   não abre, e a solução do Dynamic Island exclui o SysGuard de propósito.

Nada disso invalida o plano; muda a ordem de trabalho e o primeiro patch. As correções de texto estão
prontas na seção 4.

---

## 1. Conferência da seção 2 (tabela de auditoria)

| Afirmação do plano | O que o código mostra | Veredito |
|---|---|---|
| `SysGuard.csproj`: net10.0-windows, WinForms, 1.1.3 | `tools/SysGuard/SysGuard.csproj:5` e `:13` (WinExe + UseWindowsForms) | ✅ |
| `Program.cs`: `--service`, `--watchdog-service`, `--selftest`, `--pipetest`, `--setup`, `--status`, `--uninstall`; `RunTray`; mutex local | `Program.cs:12-13,22-23,27-31,33,154` (`Local\SysGuard.Tray`) | ✅ (faltam modos — ver 2.6) |
| `TrayApplication.cs`: `ApplicationContext`, `NotifyIcon`, menu, `WindowGuard`, estado assíncrono | `Ui/TrayApplication.cs:10-28,55,57-72,96-113` | ✅ |
| `ServiceHost.cs`: hospeda `GuardEngine`; watchdog e SCM | `Service/ServiceHost.cs:80,90,93` | ✅ |
| `PipeServer/PipeClient`: IPC, comandos de texto, DACL explícita, sequencial, timeout | `Service/PipeServer.cs:9-12,58,91-100`, `PipeClient.cs:12-32` | ✅ |
| `AppInfo.cs`: ProgramData protegidos, Run HKLM, nomes dos serviços | `Core/AppInfo.cs:11,17,35,40,53-58,70-73` (a escrita do Run está no instalador) | ✅ com ressalva |
| `ServiceInstaller.cs`: instala exe e serviços, upgrade, proteção de remoção | `Service/ServiceInstaller.cs:28,144,193,263-285,678` | ✅ |
| `app.manifest`: asInvoker, uiAccess=false, PerMonitorV2 | `app.manifest:8,14` | ✅ |
| `build.ps1`: self-contained, single-file, win-x64, testes e smoke test | `build.ps1:86,91-102` (é `--selftest`, não smoke de UI) | ✅ |
| `WindowsClipboardService.cs`: listener, retry, sequência própria, privacidade, texto/BMP/PNG | `Clipboard/WindowsClipboardService.cs:19-20,53-56,79,166-235,249-256,303-330` | ⚠️ nuance (ver 2.4) |
| `tests/Island.Windows.Tests`: integração de clipboard | `tests/Island.Windows.Tests/WindowsClipboardServiceTests.cs:13-14` | ✅ (ver 3.7) |
| `tools/SysGuard.Tests/`: bloqueador e instalador | xunit + runner próprio (`TestProgram.cs`); 211 verdes | ✅ |

Também confere: não existe nenhum listener de rede no SysGuard (só `DnsController` lê adaptadores) e o
processo `--connect-agent` como irmão da bandeja é compatível com o dispatch atual.

---

## 2. Erros e imprecisões

### 2.1 A "prévia entregue" da seção 11 não está aqui
Não há `--connect-preview` no `Program.cs`, nenhuma pasta `Connect/`, e nenhum `.patch` em
`C:\Users\israe\Downloads` nem no repositório. A seção 11 afirma que o patch passou em `git apply --check`
e foi "verificado contra os dois arquivos extraídos do snapshot", mas nunca foi compilado. Ou seja: a
Fase 0 (gate "prévia entregue") **não tem entrega** e o primeiro item real do cronograma é escrever a
prévia, não revisá-la.

### 2.2 "Não contém fontes Android" é falso para este repositório
O plano repete três vezes que não há fontes Android e que é preciso "inspecionar o repo Android antes da
implementação". Existem, em `docs/redteam/patches/`:

- `android/files/app/**` — o app principal, `com.example.focusapp`, Kotlin, AGP 9, `compileSdk 36`;
- `android-codigo/**` — análise/patch do mesmo app;
- `guardian/**` — segundo APK `com.example.focusapp.guardian`, `minSdk 30`, `targetSdk 35`,
  `foregroundServiceType="specialUse"`, alarme exato, boot receiver, device admin.

Consequências práticas para a seção 9:

- **`minSdk 30`** (moto g(20) Android 11; S23 Ultra Android 14): `MediaStore.Downloads` (API 29+) e
  `NsdManager` estão sempre disponíveis. Todo o parágrafo "para versões antigas, revisar permissões/SAF"
  pode cair — não há versão antiga no parque.
- **`targetSdk 35`**: o limite de `dataSync` do Android 15 vale; a escolha pragmática é o
  `specialUse` que o app já usa em dois serviços (com subtipo declarado), e não `dataSync`.
- **Distribuição por ADB com `debug.keystore`**: não há Play Store, logo "política do app" para revisão
  de FGS não é restrição real; o risco é OEM (`Samsung`/`moto`) e Doze, como o README do guardian já trata.
- **O app Android se chama "Foco & Bem-Estar"**; "Guardião" é o segundo APK. "Guardion Android" é nome
  novo e não existe em lugar nenhum do código — se for para renomear, é decisão de produto, não premissa.

### 2.3 "Janela STA dedicada" não descreve o código que será aproveitado
A seção 7 diz "janela STA dedicada + `AddClipboardFormatListener`". O `MessageWindowThread` real cria
`new Thread(ThreadMain) { IsBackground = true }` (`src/Island.Windows/Interop/MessageWindowThread.cs:63`)
sem `SetApartmentState` — é **MTA**. Para texto/imagem via `OpenClipboard`/`SetClipboardData` isso funciona,
mas se a fase 6 (HTML/RTF, `WM_RENDERFORMAT`) for planejada em cima de OLE/`IDataObject`, STA passa a ser
requisito e precisa ser adicionado explicitamente — não herdado.

### 2.4 Os limites de clipboard do plano não batem com os do código
| Item | Plano (seção 7) | Código hoje |
|---|---|---|
| Texto inline | 64 KiB | `MaxTextChars = 20_000` caracteres (`WindowsClipboardService.cs:19`) |
| Texto canal próprio | 2 MiB | captura não passa de 20k caracteres; o excedente é cortado em `:291` |
| Imagem | 16 MiB | `MaxImageBytes = 25 MiB` (`:20`), aceito na escrita até esse valor (`:108`) |

Como 64 KiB > 20k caracteres, uma cópia grande seria **truncada silenciosamente** antes de chegar ao
transporte. Defina um dono para o limite (captura ou envio) e alinhe as constantes antes da fase 3.
Além disso, "texto/BMP/PNG" é impreciso: a captura só produz texto e imagem convertida para BMP
(`:303-330`); PNG existe apenas no caminho de escrita (`:104-134`).

### 2.5 O dump não tem 707 arquivos
O checkout tem **885** arquivos rastreados. O número pode ter vindo de outro recorte, mas como o
documento o apresenta como fato, vale corrigir ou remover — não é reproduzível.

### 2.6 Faltam modos do `Program.cs` na tabela
O plano lista 7 modos; o código tem também `--force-uninstall`, `--tray-standalone`, `--silent` e
`--password` (`Program.cs:28-33`), documentados em `tools/SysGuard/README.md:269-279` e usados por
`verify-install.ps1`. O modo novo entra em `Program.cs:33`, **depois** de
`ApplicationConfiguration.Initialize()` (`:25`) — a frase "depois de despachar serviços" sozinha levaria
o agente para antes da inicialização do WinForms, sem DPI nem message pump.

---

## 3. O que o plano não cobre (e vai doer)

### 3.1 O "módulo compartilhado" de clipboard não fecha sem projeto novo
- `SysGuard` é `net10.0-windows` (`SysGuard.csproj:5`); `Island.Windows` é
  `net10.0-windows10.0.19041.0` (`Island.Windows.csproj:3`). Um projeto de plataforma menor **não pode**
  referenciar o maior (NU1201). Compartilhar exige um projeto novo em `net10.0-windows`.
- `WindowsClipboardService` depende de `Island.Core.Clipboard.ClipboardItem` →
  `ClipboardHistory.Classify`, de `Island.Windows.Interop.NativeMethods` (partial, `LibraryImport`,
  `AllowUnsafeBlocks`) e de `Microsoft.Extensions.Logging.Abstractions`.
- `Island.Core` (`net10.0`) carrega `Magick.NET-Q8-x64`, `PDFsharp` e
  `System.Security.Cryptography.Pkcs` (`Island.Core.csproj:6-8`). Referenciar o projeto inteiro para
  reusar 12 linhas de `ClipboardItem` coloca imagem nativa x64 dentro do `SysGuard.exe` self-contained.

**Correção:** ou (a) novo `src/Island.Clipboard.Primitives` (`net10.0-windows`, zero pacotes) com
`ClipboardItem` mínimo, `MessageWindowThread`, `ClipboardImageConverter` e o serviço com um logger
abstrato; ou (b) copiar os ~450 linhas para `tools/SysGuard/Connect/Clipboard` com atribuição e ajustar
`NativeMethods`. (b) é mais barato e mantém o single-file limpo; (a) é melhor se a fase 6 for para valer.

### 3.2 A regra de firewall exige elevação que o agente não tem
O plano quer inbound só em perfis Private/LocalSubnet e diz "não adicionar processo privilegiado". Não
existe hoje **nenhuma** regra de firewall no SysGuard. Criar regra com `netsh`/`New-NetFirewallRule`
exige administrador; um agente `asInvoker` não consegue, e deixar o Windows mostrar o prompt de firewall
na primeira escuta cria uma regra ampla por programa (e o prompt nomeia "SysGuard", não "Guardion Connect").
**Correção:** a regra nasce em `ServiceInstaller` (que já roda elevado, `ServiceInstaller.cs:28`),
condicionada à ativação do Connect, e é removida em `ForceUninstall` — e nunca dentro do agente.

### 3.3 Autostart: HKCU, não HKLM
`AppInfo.RunKeyPath` é HKLM (`AppInfo.cs:35`) e `ServiceInstaller.WriteRunKey/DeleteRunKey`
(`:263-285`) gerenciam o valor da bandeja. Escrever o Connect ali exige elevação e o `DeleteRunKey` da
desinstalação apagaria o valor do Connect junto. **Correção:** valor próprio em
`HKCU\Software\Microsoft\Windows\CurrentVersion\Run`, criado no momento em que o usuário ativa o Connect
("sem novo prompt UAC recorrente" da seção 5 só é verdade por HKCU).

### 3.4 Acoplar o Connect ao `SysGuard.exe` custa caro na distribuição
- `BinaryDiffersFromInstalled()` (`Program.cs:123`) compara o exe em execução com o instalado e oferece
  upgrade/reparo: **toda build nova de Connect** vira prompt de atualização + UAC + reinício dos dois
  serviços, mesmo sem mudança no bloqueador.
- `release.ps1` não menciona SysGuard em nenhum ponto; nenhum CI existe no repositório (não há `.github`).
  O SysGuard é publicado à mão por `tools/SysGuard/build.ps1`.
- `tools/` está fora de `DynamicIsland.slnx` de propósito (`tools/SysGuard/README.md:233`): a suíte do
  bloqueador não roda no `dotnet test DynamicIsland.slnx` do release da ilha.

**Correção mínima:** manter o código no mesmo repositório, mas publicar Connect como artefato separado
(`GuardionConnect.exe` ou `SysGuard.exe --connect-agent` com instalador/atualizador próprio), com versão
independente. Se ficar no mesmo exe, aceite explicitamente o custo acima e documente que o Connect só
atualiza junto com o bloqueador.

### 3.5 O IPC que o Connect vai copiar tem dois furos
`PipeServer` dá `FullControl` a `INTERACTIVE` (`PipeServer.cs:100`), **não verifica o SID do cliente** e lê
com `ReadLineAsync` sem limite (`:58`): um processo qualquer da sessão pode enviar bytes sem newline e
fazer o serviço SYSTEM crescer memória até estourar. `--status`/`--uninstall`/`--pipetest` dependem de
`AppInfo.PipeName` (`AppInfo.cs:32`) — não renomeie.
**Correção para o IPC do Connect:** nome próprio, DACL por SID + verificação do token do cliente
(`GetNamedPipeClientProcessId`/`GetNamedPipeClientSid`), prefixo de tamanho com teto **antes** de alocar,
e nada de comandos genéricos. Vale corrigir o `ReadLineAsync` do pipe atual de brinde.

### 3.6 Log
`Log.Init` guarda **um** caminho estático (`Log.cs:15-30`) e a bandeja usa `%TEMP%\SysGuard.log`
(`Program.cs:18-20`). Se o agente reusar o `Log`, os dois processos escrevem no mesmo arquivo e a rotação
(`:61-77`, `File.Move` + `.1`) corre entre processos. O plano já diz "log próprio" — o detalhe é que ele
tem que ser um arquivo distinto sob `%LocalAppData%\SysGuard\Connect\`, e `Log` nunca lança (`:52-57`),
então é seguro apontar para um caminho que talvez não exista.

### 3.7 Testes: três armadilhas de "verde"
- `WindowsClipboardServiceTests` faz `return` quando o clipboard não abre (`:11-12`, `:61-62`): em runner
  headless a suíte passa sem testar nada. O gate "1.000 cópias sem eco" precisa de desktop interativo e
  de falha explícita (não skip silencioso) quando o clipboard estiver indisponível.
- Os testes usam o clipboard **real** e chamam `EmptyClipboard` (`:120`): rodar a suíte apaga a área de
  transferência de quem estiver usando a máquina.
- `SysGuard.Tests` é xunit com `OutputType=Exe` e runner próprio (`TestProgram.cs`): `dotnet test` funciona
  fora do sandbox, mas dentro do sandbox do DSH o testhost oficial falha ao abrir pipe — use
  `dotnet run --project tools/SysGuard.Tests`. O plano fala de "CI" que não existe.

### 3.8 A bandeja tem dois pontos de engate que o plano não menciona
- `UpdateMenu()` (`TrayApplication.cs:166-188`) **esconde** `_toggleItem`, `_changeItem` e `_uninstallItem`
  quando o serviço está indisponível (`:171-174`). Itens de Connect não podem depender de `_available`.
- `RefreshStatusAsync` roda no timer de 5 s (`:74-76`) e na abertura do menu, com `PipeClient` de 2,5 s
  (`:101`). Nada de descoberta, transferência ou TLS nesse caminho: o menu congela.
- O `WindowGuard` varre janelas a cada 1 s (`Ui/WindowGuard.cs:37,58`); trabalho de Connect não pode
  entrar no mesmo timer.

### 3.9 Android: o plano descreve uma base que não é a do parque
Além do que está em 2.2: o app usa `ntfy.sh` para ack de bloqueio e um tópico derivado do token FCM
(`src/Island.Core/Phone/PhoneBlockAck.cs`, `PhoneTokenSync.cs`). Isso já é um canal de dados
app↔PC existente e não aparece no plano. Para Connect, decisão a tomar: reusar ntfy/FCM como fallback de
"enviar meu texto" quando o NSD falhar, ou declarar explicitamente que Connect é só LAN e que o canal
existente não é reutilizável.

### 3.10 DPI, coordenadas e hooks (detalhes que viram bug)
- `app.manifest:14` já declara PerMonitorV2; `EnumDisplayMonitors`/`GetMonitorInfo` e o hook de mouse
  trabalham em **pixels físicos**. `SendInput` com `MOUSEEVENTF_ABSOLUTE` sem
  `MOUSEEVENTF_VIRTUALDESK` normaliza só no monitor primário — com coordenada negativa o cursor vai para o
  lugar errado. O plano cita coordenadas negativas, mas não a flag.
- Misturar `Form.Bounds`/`Cursor.Position` (WinForms) com as coordenadas do hook exige conversão explícita
  (`GetDpiForWindow`/`GetDpiForMonitor`); não presuma que estão na mesma unidade.
- Hook de baixo nível que demora mais que `LowLevelHooksTimeout` (padrão 300 ms) é **removido pelo Windows
  em silêncio**. O plano acerta ao exigir callback sem bloqueio; vale escrever o número e o sintoma.
- `SendInput` em app elevado não falha com erro: não acontece nada (UIPI). O teste de aceitação deve
  verificar "nada acontece", não "erro".

### 3.11 Identidade em `%LocalAppData%` não protege contra o próprio usuário
DPAPI CurrentUser e ACL de usuário protegem contra outros usuários, não contra código rodando como o
dono da máquina — que é exatamente quem o bloqueador tenta conter. Duas consequências que o plano deve
dizer em voz alta: (a) Connect **não é fronteira de segurança** contra o usuário; (b) Connect não pode ter
caminho de código que chame `PipeClient`/`GuardEngine` para `LOCK`/`UNLOCK`, para um bug não mexer no
estado de proteção. Um `Connect` que só fala com o próprio pipe e com a rede resolve os dois.

---

## 4. Correções de texto prontas

| Onde | Trocar por |
|---|---|
| Seção 2, linha do `AppInfo.cs` | "…`SysGuardSvc`, `SysGuardWatchdogSvc`; a escrita do valor Run HKLM fica no instalador (`WriteRunKey`), não aqui" |
| Seção 2, linha do `Program.cs` | acrescentar `--force-uninstall`, `--tray-standalone`, `--silent`, `--password`; e "o modo novo entra em `Program.cs:33`, depois de `ApplicationConfiguration.Initialize()` (`:25`)" |
| Seção 2, linha do clipboard | "…texto e imagem→BMP na captura; PNG só na escrita; teto de 20.000 caracteres e 25 MiB" |
| Seção 2, linha de `build.ps1` | "…testes e `--selftest` do exe publicado (não há smoke de UI hoje)" |
| Seção 4, item 1 | acrescentar: "o `Island.Core` carrega Magick.NET/PDFsharp/Pkcs; reusar clipboard exige projeto novo em `net10.0-windows` ou cópia local" |
| Seção 7, primeiro item | trocar "janela STA dedicada" por "janela de mensagens em thread própria (hoje MTA; STA só se OLE entrar na fase 6)" |
| Seção 7, limites | 64 KiB/2 MiB/16 MiB → alinhar a 20k caracteres e 25 MiB ou mudar as constantes do serviço de origem |
| Seção 5, autostart | "HKCU `Run` próprio, criado na ativação; nunca o valor HKLM da bandeja" |
| Seção 5, firewall | "regra criada por `ServiceInstaller` na instalação, removida no `--force-uninstall`; o agente não eleva" |
| Seção 9, abertura | substituir "O app Android Guardion não está presente" por "o app é `com.example.focusapp` (Foco & Bem-Estar), Kotlin, `minSdk 30`, `targetSdk 35`, fontes em `docs/redteam/patches/`; 'Guardião' é o segundo APK" |
| Seção 9, "versões antigas" | remover o branch de SAF/permissões antigas: `minSdk 30` garante `MediaStore.Downloads` e `NsdManager` |
| Seção 10, CI | "não há CI no repositório; o gate é local: `dotnet run --project tools/SysGuard.Tests` + `tools/SysGuard/build.ps1`; `DynamicIsland.slnx` não inclui `tools/`" |
| Seção 11 | remover a prévia entregue ou reescrever como "prévia a implementar (não existe neste repositório)" |
| Seção 2, "707 arquivos" | "885 arquivos rastreados em `4735b8b`" |

---

## 5. Ordem de execução que eu recomendo

1. **Decidir a distribuição** (3.4) antes de escrever código: exe separado com atualizador próprio, ou
   Connect dentro do SysGuard aceitando o custo de atualização. Essa decisão muda o instalador, a regra de
   firewall e o autostart.
2. **Fase 0 real**: `--connect-preview` (UDP 47653, broadcast dirigido) + item de menu independente de
   `_available` + log próprio em `%LocalAppData%` + flag em HKCU. Sem TLS, sem pareamento.
3. **Extrair/copiar o clipboard** só quando a fase 3 começar; antes disso, projeto novo é peso morto.
4. **Fase 1** (identidade + mTLS + pareamento) com o IPC novo já com teto de mensagem e SID — barato agora,
   caro depois.
5. **Regra de firewall e autostart** entram junto com o primeiro instalador que publique Connect, não antes.

Enquanto o Connect não existir, o bloqueador segue no estado atual: 211 testes verdes, árvore com trabalho
não commitado de Phone, e nenhuma regra de firewall — o que é exatamente o baseline que a Fase 0 deve
preservar.

---

## 6. O que eu não verifiquei

- Links, issues e licenças da seção 3 (PowerToys, LAN Mouse, Deskflow, LocalSend, KDE Connect) — a revisão
  foi contra o código, não contra as fontes externas.
- Comportamento em aparelho Android real (Samsung/One UI, Doze, force-stop); a análise acima é de manifest,
  Gradle e código Kotlin do patch.
- Metas de desempenho da seção 10: continuam sendo objetivos, não medições.
- O conteúdo de `docs/redteam/patches/android-codigo` a fundo (só a estrutura e o manifest do app principal).
