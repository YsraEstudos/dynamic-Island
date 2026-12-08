# Guardion Connect — projeto de engenharia e implementação

**Base:** SysGuard 1.1.3 dentro do Dynamic Island 0.4.43, commit `4735b8b` ("Release v0.4.43", 18/11/2026), conferido no checkout em 01/12/2026: 885 arquivos rastreados, .NET SDK 10.0.404 e 211 testes do bloqueador verdes. O app Android é o `com.example.focusapp` ("Foco & Bem-Estar"), Kotlin, `minSdk 30`/`targetSdk 35`; as fontes estão em `docs/redteam/patches/`, e o "Guardião" é um segundo APK do mesmo projeto. Este documento descreve o sistema-alvo. **A prévia de descoberta (`--connect-preview`) foi entregue em 01/12/2026** (§11 e `docs/guardion-connect-fase0.md`); o restante — identidade, pareamento, input, clipboard, arquivos e Android — continua não implementado. Não é uma versão pronta para produção.

**Revisão de 01/12/2026:** conferência contra o código, registrada em `docs/guardion-connect-revisao-plano-mestre.md`. Correções aplicadas: prévia inexistente (§11), fontes Android existentes (§2, §9), modos e ponto de entrada do `Program.cs` (§2), limites e thread do clipboard (§2, §7), empacotamento do módulo compartilhado (§2, §4.1), firewall e autostart com elevação (§5, §5.1), acoplamento de distribuição (§4.10), furos do IPC (§5.3), CI e testes (§10) e contagem de arquivos (§2).

**Execução de 01/12/2026 — Fase 0 entregue.** O modo `--connect-preview` agora existe no repositório
(antes não existia, §11): descoberta UDP/47653 não autenticada, item próprio no menu da bandeja que
não depende de `_available`, feature flag e consentimento em HKCU e log em
`%LocalAppData%\SysGuard\Connect`. Nada de TLS, pareamento, clipboard, arquivos ou input de
mouse/teclado. **Decisão de distribuição (§4.10):** por ora o Connect vive no `SysGuard.exe` por modo
(`--connect-preview` e, depois, `--connect-agent`) e só vira artefato separado quando houver
instalador que o publique; o custo aceito é que ele só atualiza junto com o bloqueador. O teto de
mensagem do pipe atual foi corrigido de brinde; a verificação do SID do cliente continua pendente
para a Fase 1. Gate, evidências e o que falta em `docs/guardion-connect-fase0.md`.

**Execução de 01/12/2026 — Fase 1 (núcleo) entregue.** Identidade ECDSA P-256 por instalação (ID =
SHA-256 do SPKI, chave em contêiner CNG do usuário com descritor DPAPI), frames v1 com prefixo de
comprimento e teto antes de alocar, sessão TLS 1.2/1.3 validada por **pin do SPKI** (nunca aceita
certificado desconhecido fora do pareamento), handshake assinado de três mensagens sobre o mesmo
transcript, **SAS de 6 dígitos** vinculado às duas identidades e aos dois nonces, pin em
`peers.json` com as quatro autorizações desligadas por padrão, revogação e a trava de "nenhum payload
antes do pareamento". Provado por 353 testes e 15 checks do `--connect-preview --selftest` (incluindo
MITM, fingerprint errado e payload pré-pareamento); o canal TLS roda de verdade em máquina com
keystore de usuário e é pulado com aviso onde o keystore é somente leitura. Falta para o usuário: o
modo `--connect-agent` (janela de pareamento + reconexão) e a tela de Dispositivos; DNS-SD segue
pendente. **Modo agente e janela de Dispositivos entregues:** `--connect-agent` e o item
"Guardion Connect — Dispositivos..." abrem a janela com descoberta, janela de pareamento (15 s–10 min),
código SAS, lista de pares e revogação; o anúncio passou a carregar a porta de serviço. Falta a
reconexão automática, as autorizações na UI e o teste entre dois PCs reais. **DNS-SD entregue:**
`_guardion-connect._tcp.local.` com codec próprio (PTR/SRV/TXT/A, compressão com limite), anúncio pelo
grupo 224.0.0.251, ID público no TXT e a janela de Dispositivos com a opção mDNS — a descoberta de
produção da Fase 1 está no lugar, com o broadcast da prévia mantido como diagnóstico. **Reconexão
entregue:** link persistente com PING/PONG (5 s), timeout de 10 s, backoff 0,5 s→30 s, estados
Offline/Connecting/Connected/Degraded/Revoked e coluna "Link" na janela de Dispositivos. **A Fase 1
está fechada em software**; falta só o gate de dois PCs reais. Detalhes em
`docs/guardion-connect-fase1.md`.

**Execução de 01/12/2026 — Fase 2 (base) entregue.** Geometria de monitores
(`EnumDisplayMonitors`/`GetMonitorInfo`/`GetDpiForMonitor`, coordenadas negativas, vizinhança por
borda), detecção de travessia com fração no trecho compartilhado e margem de canto, máquina de captura
`Local → EnterPending → Remote → ReturnPending → Local` com `EmergencyRelease` (só suprime depois do
ACK, exige heartbeat saudável, histerese por tempo e distância), registro do que foi injetado para o
`RELEASE_ALL` e os payloads `MOVE_BATCH`/`BUTTON`/`KEY`/`WHEEL`/`RELEASE_ALL`/`INPUT_HEARTBEAT` com
teto de 64 pontos e coordenadas 0..1. **Nada é injetado no sistema ainda**: hook e `SendInput` ficam
para quando houver dois PCs e autorização para testar input. **Sessão de input entregue:**
`InputSender`/`InputReceiver` com ENTER→ACK, epoch e sequência validados, injeção pelo `IInputSink` e
`RELEASE_ALL` garantido em toda saída (LEAVE, erro de protocolo, cancelamento ou queda do canal).
**Camada Win32 entregue:** `Win32InputSink` (`SendInput` com scancode, marca `GCON` e `ReleaseAll`) e
`InputHookThread` (`WH_MOUSE_LL`/`WH_KEYBOARD_LL` em thread própria, **dry-run por padrão**), com
`InputCoordinates` puro. **Coordenador entregue:** `InputCoordinator` liga gancho → `CaptureController` →
sessão (travessia, delta acumulado no monitor de destino, Ctrl+Alt+Pause como escape e soltura por
heartbeat perdido), com o callback do gancho só enfileirando. **Recepção ligada:** o agente trata `ENTER`
com `InputGate` (recurso ligado + par pinado + autorização de input + epoch novo), injeta pelo `Win32InputSink`
via `InputReceiver` e solta tudo ao sair; a janela tem "Aceitar controle remoto" e o diálogo de
**Autorizações...** por par. Falta o botão "Controlar o outro PC" (lado emissor) e o teste em dois PCs.
Detalhes em `docs/guardion-connect-fase2.md`.

**Execução de 01/12/2026 — retry do envio.** `TransferOutcome.Interrupted` separa queda de transporte de
erro de protocolo; `FileTransferDriver.SendWithRetryAsync` reoferece o mesmo arquivo com `connect(tentativa)`
e backoff, e o botão "Enviar arquivo..." espera o link voltar e toma o canal com `LeasedTransport`. O receptor
retoma do parcial, então a queda no meio não recomeça do zero. Detalhes em `docs/guardion-connect-fase5.md`.

**Execução de 01/12/2026 — texto rico.** `CLIP_INLINE` com `format:"html"`/`"rtf"` (teto de 512 KB), leitura de
`HTML Format`/`Rich Text Format` no watcher e precedência **HTML > RTF > texto > imagem**. Detalhes em
`docs/guardion-connect-fase6.md`.

**Execução de 01/12/2026 — integração por socket real.** Um teste em loopback faz o handshake completo entre duas
identidades, pareia (SAS + confirmação), troca texto de clipboard e transfere 300 KB pelo **mesmo socket**, com o
framing e o driver de produção (inclusive canal de blocos). É o mais próximo do gate de dois PCs que se consegue
sem TLS/keystore. Detalhes em `docs/guardion-connect-fase1.md`.

**Execução de 01/12/2026 — menu do Explorer.** `ShellIntegration` grava `HKCU\Software\Classes\*\shell\GuardionConnect`
(só HKCU, sem admin) com `"<exe>" --send "%1"`; `--send "<arquivo>"` abre a janela de Dispositivos com o arquivo já
selecionado e o botão "Explorer: ligado/desligado" alterna a entrada. Falta validar no Explorer real, porque no
ambiente do agente HKCU é somente leitura. Detalhes em `docs/guardion-connect-fase5.md`.

**Execução de 01/12/2026 — abuso do protocolo de arquivo.** Quatro testes hostis (fim sem blocos, bloco de outra
transferência, frame desconhecido, aceite trocado) provam que os dois lados **terminam** e nada é publicado. De
quebra, o aceite passou a ser validado contra o id da oferta — antes o emissor aceitava o id que viesse. Detalhes
em `docs/guardion-connect-fase4.md`.

**Execução de 01/12/2026 — falha do emissor.** Teste novo (arquivo apagado entre a oferta e o primeiro bloco)
encontrou um bug real: o emissor desistia sem avisar e o receptor ficava esperando blocos para sempre — no canal
de blocos crus, pior ainda, porque o `CANCEL` em JSON era lido como cabeçalho de bloco. Agora a falha manda
**fim dos blocos** e depois o `CANCEL`; os dois lados terminam em < 1 s e nada é publicado. Detalhes em
`docs/guardion-connect-fase4.md`.

**Execução de 01/12/2026 — 5 GB.** O mesmo teste em streaming, atrás de `SYSGUARD_VOLUME_5GB=1`: **5 GB em
118,2 s**, hash igual à origem, ~10 GB de disco usados e liberados no fim. Com isso os dois itens de volume do
gate da Fase 4 (1 GB e 5 GB) estão satisfeitos; sobra o disco cheio, que precisa de unidade controlada.

**Execução de 01/12/2026 — volume de 1 GB.** O arquivo é gerado e conferido em **streaming** (o teste não segura
1 GB em memória): 512 MB em 12,7 s na suíte normal e **1 GB em 15,3 s** com `SYSGUARD_VOLUME_1GB=1`, hash igual à
origem e staging limpo. O item "1 GB" do gate da Fase 4 está satisfeito; falta 5 GB e disco cheio.

**Execução de 01/12/2026 — verificação acessível e roteiro de dois PCs.** Botão **"Verificar conexão..."** na
janela de Dispositivos roda o mesmo diagnóstico do `--connect-doctor` e mostra o relatório num diálogo copiável;
e `docs/guardion-connect-teste-dois-pcs.md` traz o roteiro completo dos gates de hardware (pareamento, input,
clipboard, arquivos, 1 GB com queda, nomes reservados) com o que registrar em cada passo.

**Execução de 01/12/2026 — status e diagnóstico de instalação.** A página `docs/guardion-connect-status.md`
resume fase, evidência, o que falta e o que só pode ser provado fora deste ambiente. Na instalação do
serviço, a falha de saúde agora mostra o **último `STATUS`** recebido na própria mensagem (antes só dizia
"não confirmou as camadas").

**Execução de 01/12/2026 — fuzz do protocolo.** Corpus determinístico (lixo textual, JSON hostil, truncamentos e
mutações byte a byte) contra **todos** os parsers de clipboard, arquivo, input e frame: nenhum lança, no máximo
devolve `false` com erro. Suíte em 688 testes verdes.

**Execução de 01/12/2026 — imagens grandes.** Acima de 2 MiB a imagem vira `CLIP_OFFER` (cache de 4 itens/60 s),
o par pede com `CLIP_GET` e recebe em blocos crus de 64 KiB com conferência de SHA-256 e teto de 32 MiB. A troca
roda dentro do laço da sessão, então nunca se mistura com transferência de arquivo. Detalhes em
`docs/guardion-connect-fase6.md`.

**Execução de 01/12/2026 — diagnóstico.** `--connect-doctor [--no-open]` verifica pasta de dados,
identidade/keystore, portas TCP 47654 e UDP 47653, pares pinados com autorizações e opções gravadas;
grava o relatório em `%TEMP%` e devolve código 2 quando há falha. Serve para responder "por que o outro
PC não aparece?" sem abrir a janela.

**Execução de 01/12/2026 — anúncio pelo agente.** O agente que escuta anuncia sozinho (broadcast ou DNS-SD) e a
janela reaproveita a mesma descoberta em vez de abrir outra — sem isso, um par com autostart ficava invisível
até alguém abrir a janela. Pertinente à Fase 1 (descoberta).

**Execução de 01/12/2026 — UI de transferência e pausa.** A janela mostra o **percentual** do envio e ganhou
**"Cancelar envio"** (cancela a tentativa, o receptor apaga o parcial e o histórico registra `canceled`), e
um indicador **"● pausado (tela cheia)"** aparece enquanto o `GamePauseMonitor` está pausado. Detalhes em
`docs/guardion-connect-fase4.md` e `docs/guardion-connect-fase5.md`.

**Execução de 01/12/2026 — maratona de input.** 300 sessões (100 quedas de canal, 100 `LEAVE`, 100
emergências) com teclas e botões pressionados sem soltar antes: em todas o receptor soltou tudo
(`ReleaseAllCount >= 1`, `HeldKeys == 0`, `HeldButtons == 0`) e parou de controlar. É a prova em software
do gate "100 desconexões sem tecla presa"; falta o teste em dois PCs. Detalhes em
`docs/guardion-connect-fase2.md`.

**Execução de 01/12/2026 — Fase 6 (imagem).** `CLIP_INLINE` com `format:"png"` (PNG em base64, hash do
arquivo, teto de 2 MiB), captura lendo imagem na thread STA do watcher, escrita por `TrySetImage` em thread
STA própria e a ponte tratando texto e imagem sem confundir os payloads. Detalhes em
`docs/guardion-connect-fase6.md`.

**Execução de 01/12/2026 — pausa em tela cheia.** `FullscreenDetector` (regra pura: cobre o monitor,
visível, classe que não é shell) + `GamePauseMonitor` (amostragem de 2 s, duas amostras para pausar e uma
para voltar). Pausado, o clipboard do Connect para de transmitir e o controle remoto é recusado com motivo
próprio, **sem derrubar o link**. Detalhes em `docs/guardion-connect-fase5.md`.

**Execução de 01/12/2026 — canal de blocos.** Os dois lados negociam `bulk:true` no aceite e os blocos vão
crus (`[tipo][tamanho][bytes]`), sem base64 e sem JSON; o fim volta a ser mensagem para o `FILE_END`.
Quem não suporta cai no caminho antigo. **100 MB caiu de 3,0 s para 1,1 s** e 20 MB de 0,3 s para 0,1 s;
cabeçalho inválido é recusado antes de alocar. Detalhes em `docs/guardion-connect-fase4.md`.

**Execução de 01/12/2026 — volume.** Prova pelo caminho de produção: **20 MB** (0,3 s) e **100 MB** (3,0 s,
6.400 blocos) com hash igual à origem e staging limpo; **50 arquivos** em sequência sem erro nem sobra; e
colisão de nome preservando o arquivo existente ("mesmo (1).txt"). Detalhes em `docs/guardion-connect-fase4.md`.

**Execução de 01/12/2026 — Fase 5 (início).** Autostart do Connect em HKCU (`SysGuardConnect` em
`...\CurrentVersion\Run`, caminho sempre entre aspas, `IsStale` quando aponta para outro executável) com
caixa "Iniciar com o Windows" na janela de Dispositivos; e limpeza de início que remove `.part` órfão,
pasta de staging e parcial vencido (TTL 24 h) sem tocar em parcial válido nem em arquivo publicado.
Detalhes em `docs/guardion-connect-fase5.md`.

**Execução de 01/12/2026 — Fase 4 (recepção) entregue.** Nome remoto saneado (último segmento,
caracteres inválidos, ADS recusado, nomes de dispositivo prefixados, 255 caracteres com extensão),
Downloads resolvido por `SHGetKnownFolderPath`, staging com `.part` na mesma unidade e rename atômico
sem sobrescrever (colisão vira " (1)"), SHA-256 incremental com teto de 8 GiB e publicação só depois de
conferir tamanho e hash, histórico JSONL com rotação e as mensagens
`TRANSFER_OFFER/ACCEPT/REJECT/CHUNK/FILE_END/COMMIT/CANCEL` (1 MiB por bloco) registradas no frame
codec. **Envio entregue:** `FileSender` (SHA-256 numa passada, blocos de 16 KiB, conferência de origem
inalterada) e `FileTransferDriver` conduzindo oferta → aceite → blocos → `FILE_END` → `COMMIT`, com
verificação de índice/offset por bloco, `CANCEL` em qualquer falha e histórico nos dois lados — provado
ponta a ponta em 40 KB. **Recebimento e envio ligados na janela:** o agente trata `TRANSFER_OFFER`
(respeitando a caixa "Receber arquivos", gravada em HKCU), o driver tolera PING/PONG do heartbeat no
meio da transferência e o link empresta o canal com exclusividade (`TryBeginExclusive`) enquanto o
envio acontece; a janela de Dispositivos ganhou "Enviar arquivo..." com andamento e resultado. Falta o
canal dedicado de arquivos, a retomada (`CHUNK_ACK`/`RESUME`), a janela de histórico (lista, abrir arquivo/pasta, excluir registro sem apagar arquivo) e os testes de
volume. **Retomada entregue:** `PartialTransferStore` guarda o `.part` + sidecar com os bytes
verificados (chave = par|nome|tamanho|hash, TTL 24 h), o aceite carrega o `offset`, o parcial só
sobrevive quando o transporte cai e o receptor relê o `.part` para semear o SHA-256 — provado com 2
blocos + queda + retomada até o hash final. Detalhes em `docs/guardion-connect-fase4.md`.

**Execução de 01/12/2026 — Fase 3 (base) entregue.** Mensagens `CLIP_OFFER/INLINE/GET/DATA/ACK/CLEAR`
com teto de **20.000 caracteres** alinhado à captura, prévia de 80 e hash SHA-256; filtro de
privacidade (recurso desligado, marcador de exclusão, marcador de segredo, aplicativo pausado, vazio,
acima do limite e formato ainda não suportado — nada é truncado em silêncio); e regras de **eco**,
**duplicado**, **ordem por origem** e **cópia local recente ganha** (2 s). Nada lê o clipboard do
usuário ainda: watcher e ligação com o agente ficam para a próxima etapa. **Watcher entregue:**
`AddClipboardFormatListener` numa janela de mensagens em thread própria, leitura com retry e detecção
dos quatro marcadores de privacidade — só leitura, sem nenhuma escrita no clipboard no código, e
`ForceUpdate` prova o caminho sem tocar na área de transferência do usuário. Falta ligar ao agente
(transmitir/aplicar), a UI e o lado Android. **Ponte entregue:** `ClipboardBridge` (filtro → dedupe/eco →
`CLIP_INLINE` para sessões com autorização de clipboard; e entrada com autorização, ordem e janela de
cópia local), `ClipboardWriter` como única escrita no clipboard do sistema, agente ligando o watcher
conforme a opção e a janela de Dispositivos com "Clipboard do Connect" (desligado por padrão) e
autorização por par. Falta o lado Android e o teste de 1.000 cópias. Detalhes em
`docs/guardion-connect-fase3.md`.

## 1. Escopo e experiência de uso

- Windows ↔ Windows: mouse e teclado atravessam a borda configurada; Ctrl+C/Ctrl+V automático para texto e, depois, imagens e formatos ricos; envio explícito de arquivos para Downloads; histórico de transferências.
- Windows ↔ Android: dentro do app Foco & Bem-Estar (módulo Guardion Connect), botão **Copiar último** (escolher PC/notebook se necessário); botão **Enviar meu texto** (app em foco); menu Compartilhar do Android; receber arquivos em Downloads; abrir arquivo/pasta, reenviar e cancelar. Não implementar mouse Android, áudio, captura de tela, desktop remoto, monitor virtual, DDC/CI ou acesso a UAC na primeira versão.
- Pareamento: descobrir automaticamente, tocar/clicar em Conectar, confirmar código nos dois dispositivos uma vez; depois reconexão automática. Nomes editáveis. A descoberta nunca autoriza o controle.
- Bandeja: Guardion Connect → Ativar, Dispositivos, Enviar arquivos, Histórico, Pausar. Janela de dispositivos com cards, presença e capacidades; para dois PCs, sugerir layout esquerda/direita e permitir arrastar. Ações de segurança do bloqueador permanecem separadas.
- Envio: selecionar destino no menu de contexto do Explorer ou arrastar arquivos sobre o card. Recebimento automático somente para pares autorizados para arquivos, com limites de espaço/tamanho, notificação e possibilidade de revogar. Não abrir executáveis automaticamente. Transferência sem Internet, em rede doméstica aprovada.
- Se offline: mostrar estado real; reconectar quando a rota voltar; não substituir clipboard com conteúdo antigo sem ação do usuário. Android em segundo plano é best effort; manter fila no emissor e indicar pendência.

## 2. Auditoria do código recebido e pontos exatos de integração

| Arquivo | Situação observada | Alteração proposta |
|---|---|---|
| `tools/SysGuard/SysGuard.csproj` | net10.0-windows, WinForms, versão 1.1.3 | Inicialmente adicionar classes C# sem alterar o runtime; novos projetos somente após necessidade comprovada |
| `tools/SysGuard/Program.cs` | `--service`, `--watchdog-service`, `--selftest`, `--pipetest`, `--setup`, `--force-uninstall`, `--status`, `--uninstall`, `--tray-standalone`, além de `--silent` e `--password`; `RunTray` e mutex `Local\SysGuard.Tray` | Adicionar `--connect-agent` em `Program.cs:33`, depois de `ApplicationConfiguration.Initialize()` (`:25`), de despachar os serviços e antes de `RunTray`; mutex e log próprios (arquivo separado, porque `Log.Init` é estático e a rotação do log corre entre processos) |
| `tools/SysGuard/Ui/TrayApplication.cs` | `ApplicationContext`, `NotifyIcon`, menu, `WindowGuard` (varredura de 1 s), atualização assíncrona de estado a cada 5 s com `PipeClient` de 2,5 s | Adicionar item Guardion Connect; inicializar agente opcional depois do logon; não bloquear timer de proteção; itens do Connect não podem depender de `_available`/`_protected` (`UpdateMenu` esconde itens quando o serviço cai); nada de descoberta ou TLS dentro de `RefreshStatusAsync` |
| `tools/SysGuard/Service/ServiceHost.cs` | hospeda `GuardEngine`; watchdog e SCM | Não modificar para rede ou input. Session 0 não é a sessão interativa |
| `tools/SysGuard/Service/PipeServer.cs`, `PipeClient.cs` | IPC do bloqueador, comandos de texto e DACL explícita (SYSTEM, Administradores, INTERACTIVE); tratamento sequencial, timeout de 10 s; **sem verificação do SID do cliente e sem teto de mensagem** (`ReadLineAsync` sem limite) | Nunca encaminhar comandos LAN a `SysGuard.Control`; não usar o pipe para dados KVM. Novo IPC local com nome próprio, ACL por SID, verificação do token do cliente e prefixo de tamanho com teto antes de alocar. Corrigir o teto do pipe atual de brinde |
| `tools/SysGuard/Core/AppInfo.cs` | caminhos ProgramData protegidos, constantes do Run HKLM, `SysGuardSvc`, `SysGuardWatchdogSvc`; a escrita do Run fica em `ServiceInstaller.WriteRunKey` | Guardar preferências/identidade Connect em `%LocalAppData%\SysGuard\Connect`, protegidas por ACL/DPAPI do usuário; autostart do Connect em HKCU `Run` próprio, nunca no valor HKLM da bandeja; não tocar `config.dat` ou backups do bloqueador |
| `tools/SysGuard/Service/ServiceInstaller.cs` | instala o exe e serviços, upgrade e proteção de remoção | Não adicionar processo privilegiado; a regra de firewall inbound (Private/LocalSubnet) nasce aqui, porque só este processo é elevado, e é removida no `--force-uninstall`; limpeza dos recursos Connect quando produção estiver validada |
| `tools/SysGuard/app.manifest` | `asInvoker`, `uiAccess=false`, `PerMonitorV2` | Preservar; sem alteração de UAC; testar DPI em todas as telas |
| `tools/SysGuard/build.ps1` | publica self-contained, single-file, win-x64; testes e `--selftest` do exe publicado (não há smoke de UI) | Manter `SysGuard.exe`; adicionar selftest Connect e smoke test da UI; rollback independente por feature flag |
| `src/Island.Windows/Clipboard/WindowsClipboardService.cs` | `AddClipboardFormatListener`, `MessageWindowThread` (thread própria, hoje MTA), retry, sequência própria, exclusão de conteúdo privado; captura texto e imagem convertida para BMP, escreve texto/BMP/PNG; tetos de 20.000 caracteres e 25 MiB | Extrair ou adaptar componentes mínimos sem dependência de WPF. Atenção ao empacotamento: `Island.Windows` é `net10.0-windows10.0.19041.0` (não referenciável por `net10.0-windows`) e `Island.Core` traz Magick.NET nativo, PDFsharp e Pkcs — preferir projeto novo `net10.0-windows` sem pacotes ou cópia local, nunca referenciar a ilha inteira |
| `tests/Island.Windows.Tests/WindowsClipboardServiceTests.cs` | testes de integração clipboard existente; voltam cedo quando o clipboard não abre, o que dá verde falso em runner headless | Adaptar casos de privacidade, retry e supressão de eco; no gate de 1.000 cópias exigir falha explícita, não skip silencioso |
| `tools/SysGuard.Tests/` | testes do bloqueador e do instalador, 211 passando em 01/12/2026, com runner próprio (`TestProgram`) | Manter todos verdes e adicionar testes de regressão de isolamento; dentro do sandbox usar `dotnet run --project tools/SysGuard.Tests`, fora dele `dotnet test` |

O checkout tem 885 arquivos rastreados em `4735b8b`; o "707 arquivos" do dump original não é reproduzível. Fontes Android **existem** no repositório, em `docs/redteam/patches/{android,android-codigo,guardian}`: app Kotlin `com.example.focusapp` (`compileSdk 36`, `minSdk 30`, `targetSdk 35`) e o segundo APK `com.example.focusapp.guardian`. Ler esse material antes da implementação e preferir APIs nativas/OkHttp; não inventar nomes de Activity, ViewModel, dependências ou estrutura Gradle.

## 3. Referências open source: o que aprender e o que evitar

| Projeto | Evidência verificada | Uso no Guardion |
|---|---|---|
| PowerToys Mouse Without Borders (MIT) | `InputHook.cs`, `Setting.cs`, serviço opcional, transferência por clipboard e configuração de bordas | Referência primária Windows/C#; adaptar código isolado com avisos MIT quando útil; não importar dependências do PowerToys inteiro nem protocolo antigo |
| LAN Mouse (GPLv3) | Rust, backend Windows, tráfego criptografado via DTLS; liveness e release de teclas; clipboard no roadmap consultado | Modelo para estado de captura, baixa latência e recuperação; implementar independentemente se não aceitar obrigações GPL |
| Deskflow | TLS por padrão, protocolo TCP documentado, input e clipboard | Comparar protocolo, topologia e tratamento de formatos; estudar licença dos arquivos antes de reutilizar |
| LocalSend (Apache-2.0) | descoberta UDP/HTTP, REST/HTTPS, oferta e tokens de upload, fluxo de envio/recebimento | Referência para UX e transferência; não presumir que seu protocolo garante retomada ou identidade autenticada por anúncio |
| KDE Connect | Android nativo, clipboard, ações de compartilhamento, notificações | Inspiração para botão de envio/cópia com app focado, integração do share sheet; revisar licença por componente |
| .NET / Win32 / Android SDK | APIs oficiais | Fonte normativa para comportamento de TLS, input, clipboard, suspensão e storage |

Links e issues para leitura antes de modificar código (não representam prova de que o nosso sistema será mais rápido; não foram revalidados nesta revisão):
- https://learn.microsoft.com/en-us/windows/powertoys/mouse-without-borders
- https://github.com/microsoft/PowerToys/blob/main/src/modules/MouseWithoutBorders/App/Class/InputHook.cs
- https://github.com/microsoft/PowerToys/blob/main/src/modules/MouseWithoutBorders/App/Class/Setting.cs
- https://github.com/microsoft/PowerToys/issues/49147 (relato de falha do clipboard afetando conexão)
- https://github.com/microsoft/PowerToys/issues/43769 (relato de latência)
- https://github.com/microsoft/PowerToys/issues/47828 (rich text)
- https://github.com/microsoft/PowerToys/issues/51971 (serviço e pareamento)
- https://github.com/feschber/lan-mouse e https://github.com/feschber/lan-mouse/blob/main/DOC.md
- https://github.com/deskflow/deskflow e https://github.com/deskflow/deskflow/blob/master/docs/dev/protocol_reference.md
- https://github.com/localsend/localsend e https://github.com/localsend/protocol
- https://github.com/localsend/localsend/issues/3393 (transferência interrompida em background)
- https://github.com/localsend/localsend/issues/1313 (muitos arquivos)
- https://github.com/localsend/localsend/discussions/1399 (relato de Samsung em background)
- https://github.com/KDE/kdeconnect-android
- https://developer.android.com/about/versions/10/privacy/changes
- https://developer.android.com/reference/android/net/nsd/NsdManager
- https://developer.android.com/privacy-and-security/local-network-permission
- https://developer.android.com/about/versions/15/behavior-changes-15
- https://developer.android.com/develop/background-work/services/fgs/service-types
- https://developer.android.com/training/data-storage/shared/media
- https://learn.microsoft.com/windows/win32/winmsg/lowlevelmouseproc
- https://learn.microsoft.com/windows/win32/api/winuser/nf-winuser-sendinput
- https://learn.microsoft.com/windows/win32/dataxchg/clipboard-operations
- https://learn.microsoft.com/windows/win32/dataxchg/wm-renderformat
- https://learn.microsoft.com/windows/win32/shell/knownfolderid
- https://learn.microsoft.com/en-us/dotnet/fundamentals/networking/quic/quic-overview
- https://www.rfc-editor.org/rfc/rfc9000.html e https://www.rfc-editor.org/rfc/rfc9221.html

## 4. Decisões e correções ao blueprint anterior

1. Não introduzir Rust/UniFFI/QUIC imediatamente: o projeto existente é C# e já distribui um único .exe. Separação de processo não implica outra linguagem. O LAN Mouse usa DTLS, não QUIC como descrito no plano anterior. Reavaliar Rust/MsQuic/Quinn apenas se os benchmarks mostrarem benefício e o empacotamento for aceitável. O reaproveitamento do clipboard da ilha também não é gratuito (TFM e pacotes, ver §2 e §7): criar projeto compartilhado só quando a fase 3 começar.
2. Usar conexões TLS independentes para controle/input, clipboard e bulk files. O primeiro transporte de input será TCP com `NoDelay=true` e filas curtas. Validar jitter, saturação e perdas antes de adicionar datagramas. QUIC streams não impedem congestionamento compartilhado; priorização explícita continua necessária.
3. Não enviar `key down/up`, botões, scroll discreto ou mudanças de foco por datagramas sem mecanismo confiável. A perda de um key-up prende modificadores. O movimento pode ser descartável apenas se houver sequência, posição acumulada e ressincronização. Nem TCP nem UDP eliminam congestionamento Wi-Fi.
4. Não executar `SendInput` como SYSTEM, não baixar driver, não mexer no secure desktop. `SendInput` é limitado por UIPI. Ao bloquear a sessão, abrir UAC ou trocar desktop, liberar input e pausar. O serviço do bloqueador tem outras responsabilidades.
5. Não sincronizar credenciais e formatos que optam por exclusão; não guardar histórico de clipboard por padrão; não ler conteúdo Android em background com root, Accessibility ou Shizuku. O botão Android opera em foreground.
6. Não bloquear a aplicação que cola enquanto espera uma rede sem limite via `WM_RENDERFORMAT`. Primeiro texto/imagem em cache com limite e envio por canal próprio. Delayed rendering só depois de medir e garantir conteúdo local, timeout e tratamento de `WM_RENDERALLFORMATS`.
7. Não definir nomes/pastas a partir de caminho remoto. Downloads resolvida pelo SO. Não usar o diretório ProgramData do serviço para arquivos do usuário.
8. Não prometer 2 ms, 15 MB RAM ou saturação de 10GbE sem medir. Definir SLOs e publicar resultados por ambiente.
9. Descoberta não é identidade: mDNS/broadcast não autenticados. Código de pareamento deve ser vinculado ao handshake criptográfico, não a hostname nem a um hash público. Sem envio de clipboard, arquivos ou input antes de autenticação e permissão específica.
10. Não acoplar o Connect ao ciclo de atualização do bloqueador sem assumir o custo: `BinaryDiffersFromInstalled()` (`Program.cs:123`) transforma toda build nova em prompt de atualizar/reparar com UAC e reinício dos dois serviços, e o `release.ps1` não publica SysGuard. Publicar Connect como artefato separado (exe/instalador próprio, versão independente) ou declarar que ele só sobe junto com o bloqueador.

## 5. Arquitetura-alvo

```
SysGuard.exe --service / --watchdog-service     [inalterados; sem listener LAN]
SysGuard.exe (bandeja + WindowGuard)            [UI local]
       │ IPC local autenticado / status
SysGuard.exe --connect-agent                   [usuário interativo; opcional]
       ├── Discovery / Presence / Pairing / Identity
       ├── Transport / ControlSession / Capabilities
       ├── Input: Capture thread + StateMachine + Injector
       ├── Clipboard: listener próprio + privacy filter + latest cache
       ├── Transfers: Scheduler + streaming + resume + history
       └── Metrics: contadores sem conteúdo sensível
                  ║ LAN TLS autenticado ║
                  Foco & Bem-Estar (módulo Connect)
```

Preferir classes com dependências injetadas e regras puras, inicialmente `tools/SysGuard/Connect/{Core,Discovery,Security,Transport,Input,Clipboard,Files,Storage,Ui,Diagnostics}`. Separar projetos quando facilitar testes multi-plataforma. O processo pode ser o mesmo executável com argumento distinto; um crash do módulo Connect não deve interromper o bloqueador. Não integrar o Connect ao watchdog protegido nem impedir que o usuário desative a conectividade. Autostart do Connect somente depois da ativação, sem novo prompt UAC recorrente — por HKCU `Run` próprio, já que a chave HKLM é do instalador. Se houver pipe de controle entre bandeja e agente, aceitar apenas operações tipadas de status e configuração de Connect, com limites de mensagem, SID do usuário, sem comandos genéricos. Itens do Connect no menu da bandeja não dependem de `_available`, e o timer de proteção (5 s) não ganha I/O de Connect. O agente não tem caminho de código para `PipeClient` ou `GuardEngine` (`LOCK`/`UNLOCK`): um bug do Connect não pode mexer no estado da proteção.

### 5.1 Descoberta e reconexão

- Produção: DNS-SD `_guardion-connect._tcp.local.` (serviço TCP), nome de exibição, versão major/minor, capacidades e identificador público não autoritativo. Usar NSD no Android e biblioteca .NET de mDNS auditada, ou APIs nativas. Fallback dirigido por interface via UDP broadcast e IP manual. Porta de serviço negociada; porta de discovery documentada, configurável. A prévia usa UDP/47653, broadcast dirigido, não é o protocolo final.
- Escopo: redes privadas aprovadas pelo usuário; firewall inbound somente perfis Private e LocalSubnet, programa e portas explícitas; sem UPnP, encaminhamento, relay, túnel nem regra Any. A regra é criada na instalação (processo elevado, `ServiceInstaller`) e removida na desinstalação; o agente não eleva nem mostra prompt de firewall. Não trocar classificação do Windows ou desligar firewall. Ignorar VPN/virtual/hotspot não selecionado; VPN e AP isolation podem bloquear descoberta. Detectar troca de IP/NIC e refazer sockets. Suportar IPv4 e IPv6 link-local com scope correto em produção.
- TTL de presença ~8 s, anúncios 2–5 s com jitter; backoff 0.5/1/2/4/8 s até 30 s, reset quando muda rede. Não confundir presença (anúncio recebido) com conexão TLS autenticada. Limitar tabela, pacote, frequência e concorrência para evitar flooding.
- Modelo: `DiscoveredUntrusted → Pairing → TrustedOffline → Connecting → Connected → Degraded/Offline`; confiança persistente separada de presença. Revogação encerra sessões atuais, remove pin e tokens. Não confiar no mesmo IP ou nome depois de reinstalação.

### 5.2 Segurança de pares

- Identidade por instalação/usuário com ECDSA P-256 e certificado/chave guardados no Windows Certificate Store ou protegidos via DPAPI CurrentUser, Android Keystore quando disponível. ID = SHA-256 do SPKI; nomes editáveis independentes de chave.
- Pareamento explícito: janela temporária iniciada pelo usuário nos dois lados, confirmação nos dois dispositivos e mecanismo SAS auditado e vinculado ao transcript/identidades da sessão (ou QR com fingerprint completo e desafio de posse). Não inventar protocolo PAKE/criptografia; adotar implementação revisada, usar pinning/mTLS após confirmação. Se SAS não estiver pronto, usar comparação do fingerprint completo como MVP; não aceitar certificados desconhecidos fora do pareamento. Nunca `return true` incondicional no callback TLS. Limitar tentativas, expirar nonces, rejeitar replay, sem 0-RTT para comandos.
- Após autenticação, autorizações independentes: `input`, `clipboard`, `fileReceive`, `fileSend`. Mostrar destinatário e estado de controle na bandeja. Revogar a qualquer momento. Android inicialmente sem permissão de input. Ao bloquear/logoff, pausar sessão interativa; sem controle de outras contas ou sessões RDP.
- Ameaças a testar: anúncio falso, MITM, certificado trocado, downgrade, replay, mensagens enormes, DoS, arquivo malicioso, traversal, ADS, link simbólico/reparse point, disco cheio, sessão bloqueada. Sem logs de texto, teclas, chaves, nomes de arquivo sensíveis por padrão. Telemetria local e opt-in para exportar diagnóstico.
- Connect não é fronteira de segurança contra o usuário local: DPAPI CurrentUser e `%LocalAppData%` protegem contra outros usuários, não contra código rodando como o dono da máquina. Não compartilhar segredo com o bloqueador nem expor caminho de código para `LOCK`/`UNLOCK`.

### 5.3 Protocolo v1 (proposta para implementação)

Negociar major/minor e limites no canal autenticado. Usar JSON UTF-8 para mensagens de controle/manifestos; prefixo de comprimento big-endian de 32 bits, máximo 64 KiB para controle e 16 KiB para mensagens de input; payload binário de clipboard/arquivo em conexões separadas. Validar tamanho antes de alocar, depth, campos e enums — o pipe atual do bloqueador não tem teto de mensagem (`ReadLineAsync` sem limite); não repetir o padrão. Nunca desserializar tipos arbitrários. Header com `kind, requestId, sessionId, seq, payload`; campos desconhecidos ignorados apenas quando versão permitir. Não colocar texto grande/base64 em mensagens de input.

- Controle: `HELLO`, `CAPABILITIES`, `PING/PONG`, `PAIR_REQUEST/CONFIRM/REJECT` (apenas sessão de pareamento), `REVOKE`, `LAYOUT_UPDATE`, `ERROR`.
- Input: `ENTER`, `ENTER_ACK`, `LEAVE`, `MOVE_BATCH`, `BUTTON`, `KEY`, `WHEEL`, `RELEASE_ALL`, `INPUT_HEARTBEAT`. Epoch da captura + sequência, modificadores associados à origem. Limites de taxa e valores. ACK antes de assumir autoridade.
- Clipboard: `CLIP_OFFER`, `CLIP_INLINE`, `CLIP_GET`, `CLIP_DATA`, `CLIP_ACK`, `CLIP_CLEAR` (não apagar clipboard remoto automaticamente por expiração local). IDs de origem, tamanho, hash, formato, timestamp de exibição, contador lógico. Android `GET_LATEST` em foreground; resposta com identidade da origem e estado de frescor.
- Arquivo: `TRANSFER_OFFER`, `ACCEPT/REJECT`, `FILE_BEGIN`, `CHUNK`, `CHUNK_ACK`, `RESUME`, `FILE_END`, `COMMIT`, `CANCEL`. ID criptograficamente aleatório e manifesto de nomes/tamanhos/hashes, autorização vinculada ao par. Recebedor confirma somente após gravar e verificar; retomada só com mesmo par, ID e manifesto e arquivo-fonte inalterado.
- Transporte: três conexões TLS autenticadas e vinculadas à mesma sessão por token efêmero; uma para controle/input (prioridade), uma para clipboard, uma ou poucas para arquivos. Uma falha de file/clipboard nunca derruba input. Duplicação de conexão resolvida por ordem estável de ID ou coordenação no handshake; timeout de handshake e cancelamento em cada operação.

## 6. Motor de mouse e teclado Windows

### 6.1 Captura, layout e injeção

- Thread Win32 dedicada com message loop, `WH_MOUSE_LL`/`WH_KEYBOARD_LL` para captura/supressão seletiva (apenas enquanto controle remoto autorizado), Raw Input para explorar movimentos físicos e polling elevado se necessário. No hook, somente decisão local de estado, enqueue não bloqueante, retorno imediato; nunca TLS, clipboard, UI, disco, await ou espera de ACK. Não misturar duas fontes de movimento. Sem hooks de teclado antes de ativação; não persistir teclas.
- `EnumDisplayMonitors` / `GetMonitorInfo`, coordenadas da área virtual (podem ser negativas), DPI per-monitor v2 já configurado no manifest. Mapear a posição relativa ao segmento de borda para destino; permitir offsets, alinhamento, monitores múltiplos e lacunas. Entrada alguns pixels para dentro; histerese evita ping-pong. Assistente de configuração esquerda/direita, layout drag-and-drop opcional depois.
- Coordenadas: `GetMonitorInfo` e o hook entregam pixels físicos; `SendInput` com `MOUSEEVENTF_ABSOLUTE` sem `MOUSEEVENTF_VIRTUALDESK` normaliza só no monitor primário e erra com coordenada negativa. Não misturar `Form.Bounds`/DPI de janela com essas coordenadas sem converter (`GetDpiForWindow`/`GetDpiForMonitor`). Hook que passa de `LowLevelHooksTimeout` (padrão 300 ms) é removido em silêncio pelo Windows. `SendInput` em app elevado não retorna erro: simplesmente não acontece (UIPI).
- Estados `Local → EnterPending → Remote → ReturnPending → Local`; `EmergencyRelease` de qualquer estado. Só suprimir depois do ACK de captura e enquanto heartbeat estiver saudável. Enquanto aguarda, manter mouse local. Bloqueio de transição em tela cheia/jogos (heurística de janela foreground + opção manual), arrasto com botão pressionado e cantos configuráveis; resistência padrão 50–100 ms configurável ou desativável.
- Enviar movimentos coalescidos em 1–4 ms conforme métricas, preservando ordem de movimentos em torno de cliques. Não descartar key-up/down ou eventos de botão. `SendInput` no destino em sessão interativa; scancodes, flag extended, testes de AltGr, ABNT2, US, dead keys, NumLock/CapsLock, wheel horizontal, múltiplos botões. Scancodes respeitam layout alvo, não garantem mesma letra em layouts diferentes. Opção de texto via clipboard em vez de tentar emular caracteres. Marcar input próprio via `dwExtraInfo`, ignorar loops; tratar input físico concorrente com prioridade local.
- Escape fixo no teclado da origem (ex. Ctrl+Alt+Pause, configurável); devolver controle por interrupção, suspensão, rede ruim, desktop bloqueado, falha ou fila cheia. `ReleaseAllKeys` para liberar apenas teclas/botões injetados pela sessão (não teclas físicas do usuário). Liberar `ClipCursor`/hooks e visibilidade do cursor em `finally`. Watchdog leve de estado no agente e lease no destino; se heartbeat expira, liberar independentemente do peer. Não interceptar Ctrl+Alt+Del nem automatizar UAC.
- Não prometer controle de programas elevados: `SendInput` obedece UIPI. MVP não usa driver, uiAccess, SYSTEM ou secure desktop. Considerar apenas solução privilegiada separada se houver requisito e auditoria de segurança; nunca usar o serviço existente como ponte.

### 6.2 Latência e recuperação

- `TcpClient.NoDelay = true`, conexão longa, fila de input pequena e movimento coalescido. Teclas/botões confiáveis; se fila confiável saturar, abortar captura em vez de manter teclas presas. Não alocar objeto por movimento na rota crítica se profiler mostrar pressão GC; structs e buffers reutilizáveis, medir antes de otimizar.
- Métricas de RTT em janela, p50/p95/p99, filas, tempo de hook, tempo de captura/injeção, perdas e reconexões. Para medir ponta a ponta, relógio sincronizado com erro quantificado ou câmera high-speed; não usar RTT/2 como certeza.
- Benchmarks antes de migrar para QUIC/DTLS: Ethernet, Wi-Fi, Wi-Fi carregado, 125/500/1000/4000/8000 Hz, transferências simultâneas. Se necessário usar datagramas somente para movimento com posição acumulada/seq e resync; manter botões e teclado em canal confiável. Datagramas QUIC não garantem entrega nem prioridade automática (RFC 9221). Confirmar suporte real no SDK escolhido.

## 7. Clipboard

- Aproveitar padrões do serviço Windows existente: janela de mensagens em thread própria (hoje MTA; STA só se OLE/`IDataObject` entrar na fase 6) + `AddClipboardFormatListener`, `GetClipboardSequenceNumber`, retries com limite e tratamento de lock perdido. `ExcludeClipboardContentFromMonitorProcessing`, `CanIncludeInClipboardHistory=0`, `CanUploadToCloudClipboard=0` devem bloquear envio; permitir pausa e lista de apps quando a identificação for confiável. Marcadores não detectam todos os segredos; aviso de privacidade e botão para desativar. Não ler clipboard se recurso desligado.
- Texto UTF-8 inline até 64 KiB (limite inicial, não de plataforma), lembrando que a captura da ilha corta em 20.000 caracteres: alinhar as constantes antes de enviar ou o excedente chega truncado. Texto maior até 2 MiB e imagens até 25 MiB (mesmo teto da captura da ilha) inicialmente por canal próprio; tamanhos ajustáveis após benchmark. Imagem PNG quando adequado (a captura atual entrega BMP); preservar formatos nativos, HTML/RTF em fase posterior com saneamento e limites. Não reescrever clipboard local se não houver conteúdo novo. Usar hash SHA-256 e id de evento `(origin, counter, random)` para dedupe, marcador privado e sequência própria ao escrever. Não retransmitir cópia recebida como se fosse nova — a supressão por número de sequência cobre a escrita própria, mas não a recópia local de conteúdo vindo do par; aí entra `(origin, counter)` + hash com janela curta. Resolver cópias simultâneas com contador lógico e desempate estável, evitar timestamp de relógio como verdade absoluta. Proteger contra evento recebido enquanto o usuário acabou de copiar localmente; não perder o clipboard local por um pacote atrasado.
- Capturar por evento, não polling constante. Cache temporário do último item permitido por origem; política de expiração (ex. 15 min, configurável), limpar ao bloquear/revogar; histórico de clipboard opcional e desligado por padrão. O histórico de arquivos continua ativo. Android consulta pares conectados e ordena por sequência lógica acordada, mostra origem; se algum peer offline, indicar que o último disponível pode não ser globalmente o mais recente. Botão cópia confirma após `setPrimaryClip` (não após apenas baixar bytes).
- Windows ↔ Windows: push assíncrono e cache antecipado, Ctrl+V funciona naturalmente. Não encaminhar `CF_HDROP` como caminhos locais inúteis. Ações de enviar arquivos explícitas na primeira versão. Copiar/colar arquivos como recurso posterior, com materialização em Downloads e só depois oferecer `CF_HDROP` local. Delayed rendering sob demanda apenas se todo caminho de falha e timeout foi medido.

## 8. Transferência de arquivos

- Windows: seletor de arquivo, drag-and-drop no painel, contexto Explorer via integração legítima do shell (com consentimento e uninstall), abrir Downloads via `SHGetKnownFolderPath(FOLDERID_Downloads)` e não assumir `%USERPROFILE%\Downloads`. Android: ACTION_SEND/ACTION_SEND_MULTIPLE, Storage Access Framework, `ContentResolver` e persistir URI permission somente quando disponível/necessário. Não confiar em paths ou tamanho informado por provider remoto; stream com limite e progresso indeterminado quando necessário.
- Destino: pasta Downloads pública (subpasta Guardion opcional, não padrão); não substituir existente, sufixo ` (1)`, ` (2)` com reserva atômica, extensão preservada, conferir nomes reservados, caracteres de controle, `..`, barras, caminhos absolutos, UNC/ADS, NUL, links e reparse points. Resolver e verificar containment, abrir staging criado exclusivamente pelo agente, não seguir symlinks. Windows `.part` em staging na mesma unidade, rename atômico sem overwrite; Android MediaStore.Downloads com `IS_PENDING=1`, publicar após validação; fallback SAF explícito se provider/device exigir. Limpar temporários em cancelamento ou expiração; preservar apenas se retomada autorizada. Aplicar metadados de procedência apropriados quando possível, deixar antivírus padrão funcionar. Nunca executar ou descompactar automaticamente.
- Transferir streaming com buffers reutilizados de 256 KiB–1 MiB (medir), SHA-256 incremental e hash por bloco para retomada; não carregar arquivo inteiro em RAM, não comprimir vídeo/zip por padrão; compressão opcional para dados compressíveis e somente se throughput melhora. Confirmar bytes e hash antes do commit. Em queda, negociar próximo bloco verificado; validar arquivo original não mudou. Se Android provider não oferece seek, limitar retomada ou reabrir stream e indicar custo. Cancelamento explícito, backpressure, limites de arquivo/disco e quota de staging.
- Uma transferência inicialmente, 2–4 concorrentes somente se medição melhora throughput de lotes pequenos. Pacing adaptativo para preservar input quando RTT/fila sobe; evitar uma transferência de 20 GB saturar Wi-Fi. Progresso local a 4 Hz; rede sem eventos de UI por chunk. Velocidade móvel estimada por EWMA, ETA somente quando há amostra válida.
- Histórico persistente (SQLite ou JSONL com compactação no MVP). `transferId, peerId, direction, fileName, size, verifiedBytes, state, startedAt, finishedAt, localUri/path, errorCode`; estados queued/offered/accepted/running/paused/verifying/completed/failed/canceled. Ações abrir, abrir pasta, repetir (só se arquivo fonte existe), cancelar, excluir registro (não apagar arquivo por padrão). Transações, limite de retenção, limpar histórico explicitamente.
- Recebimento automático é decisão por peer. Arquivo desconhecido nunca aparece sem autenticação. Para novos pares, confirmar oferta antes da transferência. Para pares próprios, usuário habilita recebimento automático e pode revogar. Em Android, informar disponibilidade real (app aberto / serviço ativo / offline).

## 9. Android

- App real: `com.example.focusapp` ("Foco & Bem-Estar"), Kotlin, `compileSdk 36`, `minSdk 30`, `targetSdk 35`, assinado com `debug.keystore` e instalado por ADB (sem Play Store), com um segundo APK `com.example.focusapp.guardian` ("Guardião") que usa FGS `specialUse`, alarme exato, boot receiver e device admin. Fontes em `docs/redteam/patches/`; contrato entre os APKs em `ProtectionContract`/`GUARDIAN_CONTROL`, que o Connect não pode quebrar. Connect é um módulo dentro do app principal, não um app novo.
- Tela única Guardion Connect, card `Última cópia` com origem, horário, estado e botão `Copiar`; em foreground, obter item autenticado mais recente dos pares, copiar `ClipData.newPlainText` via `ClipboardManager.setPrimaryClip`. Para Android → Windows, botão `Enviar meu texto` lê `primaryClip` quando Activity está focada; também `ACTION_SEND` text/plain para enviar diretamente. Não usar overlay invisível, ADB, serviços de acessibilidade ou root para ler clipboard escondido. Android 10+ restringe leitura sem foco.
- Share sheet: `ACTION_SEND` e `ACTION_SEND_MULTIPLE` com URI temporária, abrir destino em Activity, confirmação e notificação. Recebimento em `MediaStore.Downloads` com `DISPLAY_NAME`, `MIME_TYPE`, `RELATIVE_PATH=Download/`, `IS_PENDING=1`; liberar após verificar tamanho/hash, limpar registro em falha definitiva. `minSdk 30` garante `MediaStore.Downloads` e `NsdManager`: não há branch de versões antigas nem SAF de fallback por versão. Não pedir MANAGE_EXTERNAL_STORAGE.
- NSD via `NsdManager`, rede selecionada por ConnectivityManager; `MulticastLock` quando necessário e somente durante descoberta; `ACCESS_LOCAL_NETWORK` e/ou picker de NSD conforme a target API (hoje `targetSdk 35`, ainda não exigido; acompanhar a documentação de Android 17). Se usuário nega permissão, exibir ação clara; não insistir nem contornar.
- Background: serviço de primeiro plano com notificação visível durante transferência iniciada pelo usuário, tipo adequado às APIs e à política do app (o app já usa `specialUse` com subtipo declarado; `dataSync` sofre o limite de 6 h/24 h do Android 15 quando em background), restrições de inicialização e Doze. Avaliar Companion Device Manager somente se enquadrado. Não prometer que app morto receberá instantaneamente; fila no PC e retomar quando Android abrir/ficar disponível. Testar Samsung/One UI, tela desligada, economia de energia, trocar Wi-Fi, force stop e VPN do bloqueador. Não alterar regras de bloqueio para forçar conectividade; oferecer permissão local mínima se necessário.

## 10. Plano de execução e critérios de aceite

| Fase | Entrega | Gate antes de seguir |
|---|---|---|
| 0 | Auditoria, feature flag, agente isolado; **escrita** da descoberta não autenticada (`--connect-preview`, hoje inexistente) | build SysGuard, testes existentes (211 verdes), `--selftest` e descoberta em dois PCs; falha não muda estado do bloqueador |
| 1 | Discovery final, identidade persistente, TLS mútuo, pairing confirmado, reconexão, revogação | MITM/fingerprint incorreto rejeitados; reiniciar app/PC, mudar IP; nenhum payload pré-pareamento |
| 2 | Input Windows (uma borda e teclado), emergência, DPI/layout, perda de sessão | nenhum stuck key em 100 desconexões simuladas; hotkey local e lease funcionam; sem acesso UAC; testado em dois PCs reais |
| 3 | Clipboard texto, privacidade, Android texto sob demanda | 1.000 cópias sem eco; conteúdo privado nunca transmitido; concorrência não perde cópia local; texto Android funciona focado |
| 4 | Transferências Win↔Win e Android↔Win, downloads, histórico, cancelamento/retomada | 1 B, 10 MB, 1 GB, 5 GB, 1.000 arquivos, Unicode, colisões, path traversal e hash incorreto; queda em 10/50/90%; disco cheio; sem arquivo final parcial |
| 5 | UI final, share sheet, contexto Explorer, autostart, pausa em jogos, recuperação | uso diário por 48–72h, reboot/sleep/VPN, Android bloqueado/doze; regressão completa de proteção e upgrade |
| 6 | Clipboard imagem/HTML/RTF, materialização de arquivos, otimizações comprovadas | sem congelar apps ao colar; medir taxa/latência com transferência simultânea; compatibilidade Explorer/Office/navegadores |

Antes da fase 0, decidir a distribuição (§4.10) e confirmar que a regra de firewall nasce no instalador (§5.1): as duas mudam instalador, autostart e critério de aceite. Fases 3 e 4 podem ser paralelas depois da fase 1, mas só integrar código quando gates correspondentes passarem. Não transformar escopo em streaming de vídeo ou áudio antes do núcleo funcionar.

### Metas de desempenho (objetivos, não resultados medidos)

- Descoberta em até 3 s p95 em LAN saudável; reconexão até 5 s p95 após rota disponível.
- Input: RTT p95 < 8 ms cabeado, < 20 ms Wi-Fi saudável (medir RTT; latência real de captura→injeção separada). Callback de hook p99 < 1 ms, nenhuma espera de rede. Sob carga de arquivo, aumento p95 de RTT < 10 ms versus baseline ou reduzir taxa. Troca de tela sem contar resistência configurada < 50 ms p95.
- Clipboard texto pequeno: disponível remoto em < 150 ms p95 com sessão estabelecida; Android botão < 300 ms p95 em LAN saudável. Caso offline, não fingir cópia nem colar conteúdo desatualizado sem indicação.
- Transferência: alcançar ≥ 80% do menor limite sustentável entre iperf3 TCP, leitura/gravação do storage e interface de rede, em arquivo grande, sem comprometer input. Comparar LocalSend no mesmo hardware e condições; registrar MB/s, p95, CPU e pico RSS. Ethernet 1Gb/s teórico 125 MB/s, não uma garantia de throughput. Não comparar Internet contratada com LAN.
- Recursos: meta idle adicional < 1% CPU média por máquina em 10 min e memória estável por 72h; baseline antes de fixar meta RAM. 10.000 trocas simuladas, nenhum input preso, nenhuma perda de proteção. Não divulgar números como alcançados sem logs de benchmark.

### Testes

- Unitários: parsing, frames truncados, limites, state machine, coalescing, sequência/epoch, layout negativo/misto, nomes e colisões, privacidade/eco, transferência resume/hash, permissões por peer, TTL, reconexão.
- Fuzz (01/12/2026): corpus determinístico (lixo textual, JSON hostil, truncamentos e mutações) contra **todos** os parsers do protocolo — nenhum lança, no máximo devolve `false` com erro.
- Integração: TCP/TLS loopback com certificados válidos/errados, rede simulada com delay/loss, clipboard em thread própria e formatos privados, arquivo streaming/retomada, história persistida, cancelamento, crash de módulo e preservação do serviço.
- Manuais: PC/notebook reais Windows 11, resolução diferente, 100/125/150/200% DPI, ABNT2/US, mouse desconectado, scroll, jogos fullscreen, suspensão/logoff/UAC (pausa), troca de Wi-Fi, isolamento de AP, VPN, firewall, Android Samsung e outro dispositivo se disponível, Android em foco/fora de foco, share sheet, Downloads, 5 GB, queda e retomada. Não teste global de input em máquina de produção sem escape e plano de rollback.
- CI: não há pipeline no repositório hoje, e `tools/` está fora de `DynamicIsland.slnx` de propósito — o `dotnet test` da ilha não cobre o bloqueador. Gate local: `dotnet run --project tools/SysGuard.Tests` (runner próprio; o testhost oficial não abre pipe dentro do sandbox), `tools/SysGuard/build.ps1` e o `--selftest` do exe publicado. Criar o pipeline antes de prometer gate automático; pipeline Android depois de receber código. Guardar versão do SO, hardware, NIC, hash do commit, métricas e pass/fail. Não publicar release nem atualizar automaticamente o PC antes de teste e consentimento.

## 11. Prévia implementada (Fase 0)

A prévia **existe** agora em `tools/SysGuard/Connect/`, com `--connect-preview` no `Program.cs` e no
menu da bandeja. O que ela entrega, em processo próprio (mesmo exe, fluxo separado):

- modo `--connect-preview` em `Program.cs`, item no menu da bandeja independente de `_available`, feature flag e consentimento em HKCU e log próprio em `%LocalAppData%\SysGuard\Connect`;
- descoberta broadcast IPv4 dirigida (UDP/47653 na prévia; DNS-SD é o alvo de produção), com escolha de interface, consentimento, lista de anúncios não autenticados, expiração, limites e selftest de codec/sub-rede;
- sem pareamento TLS, envio, clipboard remoto, controle de mouse/teclado, app Android nem reconexão automática de produção. Não ativar em redes públicas.

Gate: `build.ps1` completo (testes + selftest), descoberta vista em dois PCs e nenhum estado do
bloqueador alterado. Em 01/12/2026: suíte com 302 testes verdes, `--selftest` e
`--connect-preview --selftest` verdes, smoke da UI verde e dois processos independentes se
descobrindo pelo caminho de broadcast real; o gate de dois PCs reais fica pendente de hardware e está
detalhado em `docs/guardion-connect-fase0.md` (junto com o motivo de o `build.ps1` self-contained não
ter rodado nesta sessão). Para instalar o módulo completo, seguir os gates da seção 10 e obter o
código Android em `docs/redteam/patches/`. Não modificar o bloqueador para acomodar a conectividade.
