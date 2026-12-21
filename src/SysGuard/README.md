# SysGuard - bloqueio de conteúdo adulto para Windows

> **Estado atual (v0.4.77+):** o bloqueio de rede/hosts/DNS do SysGuard foi **aposentado** e substituído pelo módulo Mental / Rotina Blindada do Dynamic Island. O serviço SysGuard permanece instalado apenas para limpar travas legadas (`RemoveProtectionDetailed`) e responder ao canal de controle; o agente Guardion Connect roda dentro do Dynamic Island. As seções abaixo sobre ativar/desativar bloqueio são históricas; `verify-install.ps1` testa o modo legado e não se aplica a instalações novas.

App standalone (fora do Dynamic Island) para bloquear pornografia no Windows inteiro, sem depender
do navegador. É um único `SysGuard.exe` self-contained (não precisa de .NET instalado): você copia
para o notebook, executa uma vez, cria a senha, e ele se instala e passa a subir junto com o Windows.

A bandeja usa um ícone neutro (escudo) que fica nos **ícones ocultos** (seta para cima ao lado do
relógio). O menu permite desativar, alterar a senha ou desinstalar — tudo com senha. Não existe
janela principal nem nenhum texto sobre o conteúdo bloqueado na interface.

**Versão 1.1.0:** o filtro de DNS passou de CleanBrowsing *Family* para *Adult* e a política
`ForceYouTubeRestrict` foi removida. O modo restrito do YouTube que a 1.0 forçava (e que escondia
resultados de vídeo) não é mais aplicado; valores antigos são apagados do registro na atualização.
SafeSearch de **busca** do Google/Bing continua forçado — ele não restringe o YouTube.

**Versão 1.1.1:** corrige a atualização sobre uma instalação existente quando a bandeja antiga ainda
está aberta. Antes, substituir o `SysGuard.exe` em uso falhava com *"Access to the path is denied"*
(o Windows não deixa substituir nem apagar uma imagem em uso); agora o exe antigo é renomeado para
`SysGuard.exe.old` antes da troca e removido na hora ou no próximo boot.

**Versão 1.1.2:** endurece os caminhos de falha: o exe anterior só é descartado no fim de uma
instalação bem-sucedida (a falha tardia devolve a versão anterior de verdade), o rollback para os
serviços antes de trocar o arquivo de volta, uma instalação nova sobre uma pasta que ficou com o exe
em uso se recupera em vez de abortar com "Access to the path is denied", e a caixa de erro mostra o
caminho do log (`%TEMP%\SysGuard.log`).

**Versão 1.1.3:** o **X/Twitter fica bloqueado o tempo todo**, também fora das sessões do Pomodoro
Angry (bloco fixo no hosts, com marcadores próprios). Para abrir o X é preciso usar o menu da
bandeja → "Desativar proteção…" com a senha (vale até o próximo reinício) — ou pedir uma versão sem
esse bloco.

## Como o bloqueio funciona (três camadas + reforços)

1. **DNS de bloqueio adulto (principal):** todos os adaptadores com rota padrão passam a usar o
   CleanBrowsing **Adult** (`185.228.168.10` / `185.228.169.11` + IPv6 `2a0d:2a00:1::1` /
   `2a0d:2a00:2::1`), que bloqueia pornografia no DNS e **não** força o modo restrito do YouTube.
   O SafeSearch de busca do Google/Bing continua sendo imposto pelo próprio DNS do filtro Adult.
   O DNS original é guardado e restaurado ao desativar; ao aplicar/restaurar o cache de DNS é
   limpo (equivalente a `ipconfig /flushdns`).
2. **Arquivo hosts (reforço):** lista embutida com ~4.200 domínios adultos apontando para
   `0.0.0.0`/`::`. Cobre o caso de o DNS ser contornado por algum app. Enquanto protegido, o mesmo
   bloco também relaciona os **nomes dos resolvedores DNS-over-HTTPS conhecidos** (`dns.google`,
   `cloudflare-dns.com`, `mozilla.cloudflare-dns.com`, `dns.quad9.net`, `doh.opendns.com`, …): o
   navegador não consegue cair num DoH fora do filtro só por nome. Isso **não** bloqueia DoH por IP
   fixo (`https://1.1.1.1/dns-query`), VPN ou proxy — ver "Limitações conhecidas".
   Além disso, o **X/Twitter** (`x.com`, `www.x.com`, `mobile.x.com`, `twitter.com` e variantes) fica
   bloqueado **o tempo todo** por um bloco fixo (`# >>> SysGuard distraction block (always on) >>>`),
   independente de sessão do Angry (versão 1.1.3+).
3. **Políticas de navegador:** desliga DNS-over-HTTPS e força SafeSearch de busca (Google/Bing) no
   Chrome, Edge, Firefox, Brave, Chromium e Vivaldi (sem isso os navegadores poderiam ignorar o DNS
   do sistema). **Não** força mais o YouTube Restricted Mode: a política `ForceYouTubeRestrict` foi
   removida de propósito na 1.1. Também minimiza janelas de navegador cujo título denuncia conteúdo
   adulto.

**Reforço do Pomodoro Angry (Dynamic Island):** durante uma sessão Angry (foco e intervalo), o
serviço acrescenta ao hosts (com marcadores próprios, removíveis) os sites de distração
`youtube.com`/`youtu.be`, `twitter.com`/`x.com`, `instagram.com` e `reddit.com` (variantes `www`/`m`
incluídas) e a bandeja minimiza janelas de navegador cujo título cita esses sites. A exceção é a
janela final de 60 s de um intervalo rodando: só Twitter/X e Instagram ficam liberados; YouTube,
Reddit e o filtro adulto continuam valendo. Ao terminar a sessão o bloco é removido. Detalhes em
"Integração com o Pomodoro Angry".

O serviço `SysGuardSvc` (roda como SYSTEM) reaplica as camadas a cada poucos segundos se algo for
alterado por fora. Um segundo serviço pequeno, `SysGuardWatchdogSvc`, vigia o principal e o religa
se ele parar; o principal também vigia o vigia. Os dois serviços têm **recovery actions** do SCM
(restart em 5 s / 10 s / 30 s, contador reiniciando a cada 24 h) para quedas.

Parar/desinstalar pela bandeja exige senha. Parar o serviço pelo Gerenciador de Serviços (admin)
restaura o sistema (é a válvula de segurança) — mas, com o vigia, a proteção volta sozinha em poucos
segundos, a menos que os **dois** serviços sejam parados. Documentado como limite: quem é
administrador da máquina sempre vence.

## Instalação (no notebook)

1. Copie `SysGuard.exe` para o notebook.
2. Execute com duplo clique. O UAC pede permissão de administrador.
3. Crie a senha (mínimo 6 caracteres) e confirme. **Anote-a**: não há recuperação automática.
4. O exe se copia para `C:\ProgramData\SysGuard`, registra **os dois serviços** (principal + vigia),
   inicia o bloqueio e inicia a bandeja. O ícone aparece nos ícones ocultos da barra de tarefas.
5. Reinicie o Windows uma vez para conferir o início automático (serviços + bandeja).

A partir daí: `Windows + login` → navegação filtrada; clique no ícone oculto → menu.

## Atualizar uma instalação existente (1.0 → 1.1)

Não é preciso desinstalar nem perder a senha: o exe novo se atualiza por cima.

1. Copie o `SysGuard.exe` novo para o notebook (pode ser em qualquer pasta, menos em cima do exe
   instalado em `C:\ProgramData\SysGuard`).
2. Dê duplo clique. O exe detecta a instalação existente e pergunta se quer **atualizar/reparar**
   ("Já existe uma instalação… Atualizar/reparar com esta versão? A senha é mantida."). Responda
   **Sim** e aproveite o UAC.
   - Se o serviço não estiver respondendo, ele oferece **Reparar**; o menu da bandeja também tem
     **Reparar instalação (administrador)…**. Atenção: o item do **menu da bandeja** roda a versão
     **instalada** — depois de uma atualização, use o arquivo novo (duplo clique) para aplicar uma
     versão mais recente; o menu só é atualizado no próximo logon/reboot.
3. O reparo para os dois serviços, copia o exe novo, mantém a senha e religa a proteção. **Não é
   preciso fechar a bandeja**: se ela estiver rodando a partir do exe instalado, o instalador renomeia
   o exe antigo para `SysGuard.exe.old` (o Windows permite renomear uma imagem em uso) e põe o novo no
   lugar. O exe antigo é apagado em seguida ou, se ainda estiver em uso pelo processo antigo, no
   próximo boot. Na primeira aplicação ele já faz a migração:
   - DNS dos adaptadores passa do CleanBrowsing **Family** para o **Adult** (IPs `185.228.168.10/…`);
   - os valores antigos `ForceYouTubeRestrict` são **apagados** do registro (HKLM Chrome/Edge e
     HKCU do usuário), além das políticas de SafeSearch/DoH continuarem ativas;
   - o hosts é recomposto pelo novo serviço (blocos de adulto/anti-DoH/Angry recalculados).
4. **Reinicie o Windows** (recomendado) para a bandeja nova entrar no lugar da antiga e o `.old` ser
   removido. A proteção de rede já está valendo antes do reboot.
5. **Feche e reabra os navegadores** (Chrome, Edge, Firefox, Brave…). Eles leem as políticas do
   registro só ao iniciar; o modo restrito do YouTube some na próxima abertura.
6. Confira: `chrome://policy` / `edge://policy` (sem `ForceYouTubeRestrict`) e YouTube com os
   resultados normais. O bloqueio de pornografia continua pelo DNS Adult + hosts.

Se precisar conferir a versão instalada, abra `C:\ProgramData\SysGuard\state\install.dat` (registra a
versão da última instalação). A 1.1.0 é a primeira com o filtro Adult; a 1.1.1 é a que atualiza
sobre uma instalação existente com a bandeja aberta; a 1.1.3 adiciona o bloqueio fixo do X/Twitter.

## Menu da bandeja

- **Proteção ativa / desativada** — status (e aviso de VPN/túnel ativo, quando houver).
- **Desativar proteção…** — pede a senha; restaurar DNS/hosts/políticas até o próximo reinício
  (inclui o bloqueio fixo do X/Twitter da 1.1.3+).
- **Ativar proteção** — reaplica tudo.
- **Alterar senha…** — pede a senha atual e a nova.
- **Desinstalar…** — pede a senha, restaura o sistema e agenda a remoção dos serviços/pasta.

Desbloquear vale só para a sessão atual: ao reiniciar o Windows, o serviço volta protegido.

## Se o serviço não responder

O instalador só conclui depois que o serviço responde ao canal de controle. Se falhar, ele reverte
a instalação sozinho e guarda os logs em `%TEMP%\SysGuard.log`, `%TEMP%\SysGuard-service.log` e
`%TEMP%\SysGuard-watchdog.log`. Para testar só o canal (não instala nada):
`SysGuard.exe --pipetest` (mostra uma caixa com o resultado) ou `SysGuard.exe --pipetest --silent`
(código de saída 0 = OK).

O menu mostra **Reparar instalação (administrador)…**, que reaplica sem trocar a senha (UAC).

### "Não foi possível copiar o executável: Access to the path is denied."

Sintoma das versões até a 1.1.0: a bandeja antiga estava rodando a partir de
`C:\ProgramData\SysGuard\SysGuard.exe` e o Windows não deixa substituir nem apagar uma imagem em uso.
A 1.1.1 renomeia o exe em uso antes da troca e não falha mais. Se o erro aparecer com uma versão
antiga, encerre a bandeja no Gerenciador de Tarefas (o `SysGuard.exe` do seu usuário, o que fica nos
ícones ocultos) e execute o exe novo de novo; o serviço de rede continua ativo e a bandeja nova volta
no próximo logon.

A partir da 1.1.2 a caixa de erro mostra o caminho de `%TEMP%\SysGuard.log`; as últimas linhas desse
arquivo dizem qual arquivo/caminho exato o Windows negou (origem ou destino) e o que foi tentado.

Recuperação manual (se algo quebrar), em um prompt **administrador**:

```powershell
sc stop SysGuardWatchdogSvc
sc stop SysGuardSvc          # parar o principal já restaura hosts/DNS/políticas
sc delete SysGuardWatchdogSvc
sc delete SysGuardSvc
reg delete "HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run" /v SysGuard /f
Remove-Item -Recurse -Force C:\ProgramData\SysGuard
```

O mesmo `sc stop` funciona no Gerenciador de Serviços (services.msc): parar um serviço só não
desliga a proteção, porque o outro o religa; parar os dois desliga.

A recuperação pelo próprio exe continua disponível **com o serviço fora** e agora exige a senha:

```powershell
$b64 = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes('sua-senha'))
SysGuard.exe --force-uninstall --silent --password $b64   # terminal elevado
```

Sem senha (ou com senha errada) ele recusa com código de saída 5 e **não** restaura nem apaga nada.
Se o arquivo de senha estiver ausente/corrompido, use a recuperação manual acima — é a saída
documentada para esse caso (quem é administrador consegue remover a pasta de qualquer forma).

## Integração com o Pomodoro Angry (Dynamic Island)

A ilha grava o estado vivo da sessão em
`C:\Users\<usuário>\AppData\Local\DynamicIsland\angry-live.json` (um arquivo por perfil, escrito a
cada mudança e a cada ≤5 s enquanto ativa). O serviço SYSTEM procura esse arquivo em **todos os
perfis de usuário**, no máximo uma vez a cada 3 s (cache), e a bandeja lê o do usuário logado.

Formato lido (tolerante a camelCase/PascalCase e a variações): `active`, `locked`, `endMs`/`endUtc`
(fim estimado da sessão), `savedAtMs`/`savedAtUtc`, e o objeto `timer` (`phase`, `remainingMs`,
`running`). O bloqueio extra vale enquanto `active && endMs > agora` — foco e intervalo:

- **Hosts:** bloco `# >>> DynamicIsland Angry: temporary distraction block >>>` com YouTube (e
  `youtu.be`), Twitter/X, Instagram e Reddit, em IPv4 e IPv6. Fica aplicado durante a sessão inteira;
  é removido quando a sessão termina. Na janela final de 60 s de um intervalo rodando
  (`locked=false`, `timer.phase="Break"`, `timer.running=true`, faltando ≤60 s), o bloco continua no
  hosts mas **sem** as linhas de Twitter/X e Instagram — é a única liberação. YouTube, Reddit e as
  camadas de conteúdo adulto continuam bloqueados. Intervalo parado esperando o Start manual
  (`running=false`) não libera nada. **Atenção (1.1.3+):** como o X/Twitter têm bloqueio fixo no
  hosts, essa janela de liberação agora solta só o Instagram; o X só abre com a proteção desativada
  (senha) até o próximo reinício.
- **Bandeja:** minimiza janelas de navegador cujo título cita esses sites (mesma heurística de
  títulos do Dynamic Island: `YouTube`, `Twitter`, `Home / X`, `Nome on X:`, `Instagram`, `Reddit`,
  `r/sub`). Nos 60 s finais do intervalo, só Twitter/X e Instagram deixam de ser minimizados.

Matar a ilha durante o Angry **não** desliga o bloqueio de rede até o fim previsto da sessão: o
serviço lê o arquivo em disco, não a memória da ilha. A janela de liberação também é recalculada a
cada ciclo a partir de `savedAtMs` + `timer.remainingMs`: um arquivo parado (ilha morta) libera no
máximo o que faltava dos 60 s e volta a bloquear sozinho, sem depender de nenhuma flag gravada.

## VPN/túnel e DoH (limites honestos)

O serviço detecta adaptadores de túnel ativos (Cloudflare WARP, Tailscale, WireGuard, OpenVPN…) e
DNS apontando para proxy local (ex.: `127.0.2.2/3`, típico do WARP). Ele **não derruba a VPN**: isso
quebraria o uso e exige decisões do dono da máquina. O que ele faz é avisar no `--status`
(sufixo `VPN`), no log (`%ProgramData%\SysGuard\logs\service.log`) e na bandeja: com VPN ativa, a
camada de DNS pode não valer para o tráfego dela.

Limitações conhecidas:

- **administrador da máquina vence**: `sc stop` dos dois serviços, take-ownership, Safe Mode,
  trocar o binário, editar o hosts como admin etc. O objetivo é fechar o caminho fácil e impulsivo.
- **VPN/proxy/WARP/Tailscale**, navegador portátil com DoH próprio ou DoH por IP fixo furam a camada
  de DNS; o hosts só bloqueia nomes. Uma rede com DNS interno corporativo também conflita com o DNS
  do filtro adulto; nesse caso desative a proteção com a senha e reative fora da rede.
- **`--force-uninstall`/`--reset`** exigem a senha atual/do gate local — é atrito, não barreira:
  `sc delete` e services.msc contornam de qualquer forma.
- **recovery actions** cobrem falha/crash, não parada limpa: é o vigia (serviço gêmeo) que cobre o
  `sc stop`. Parar os dois serviços ainda desliga.
- Não bloqueia conteúdo adulto em aplicativos que não sejam navegador (ex.: um app de mensagens);
  as camadas de rede/hosts ainda valem para os domínios bloqueados.
- **Filtro Adult x Family:** o Adult bloqueia pornografia no DNS e mantém SafeSearch de busca do
  Google/Bing, mas é menos rigoroso com conteúdo adulto "mixed" e não força modo restrito no
  YouTube (era exatamente o que escondia resultados). A lista de hosts cobre os domínios adultos
  conhecidos como reforço.
- SafeSearch de **busca** (Google/Bing) continua forçado — é busca, não o player do YouTube.

## Guardion Connect (prévia de descoberta)

A Fase 0 do Guardion Connect entrega **só descoberta não autenticada** na rede local. Ela existe para
provar que dois computadores se veem antes de existir qualquer pareamento:

- `SysGuard.exe --connect-preview` abre a janela da prévia; o mesmo comando está no menu da bandeja
  (**Guardion Connect (prévia)...**), que aparece mesmo com o serviço de proteção fora — esse item
  não depende do estado da proteção;
- a descoberta só começa depois que o usuário marca a caixa e aceita o aviso; a escolha fica em
  `HKCU\Software\SysGuard\Connect` (nunca HKLM e nunca no `config.dat` do bloqueador);
- anúncio UDP na porta 47653, broadcast dirigido por interface, TTL de presença de 8 s, teto de 64
  pares e limite de 20 pacotes/s por origem; nada de TLS, pareamento, clipboard, arquivos ou
  mouse/teclado;
- log próprio em `%LocalAppData%\SysGuard\Connect\connect.log`;
- o módulo não referencia `PipeClient` nem `GuardEngine`: um bug dele não muda o estado da proteção,
  e a thread do `WindowGuard`/timer de 5 s não ganha I/O de rede.

Campos do anúncio: nome do computador, identificador de instância, versão do app, capacidades
(`prévia`) e sistema operacional. Tudo **não autenticado**: ver o anúncio não prova identidade.

| Comando | O que faz |
|---|---|
| `--connect-preview` | abre a janela |
| `--connect-agent` | abre a janela **Dispositivos** (agente TCP + janela de pareamento + pares) |
| `--connect-agent --smoke-ui --seconds 2` | abre a janela de Dispositivos e fecha sozinha (build.ps1) |
| `--connect-preview --identity` | mostra ID/fingerprint desta instalação e se ela pode servir TLS |
| `--connect-preview --peers` | lista os pares pinados (nome, fingerprint, data) |
| `--connect-preview --enable` / `--disable` | grava/limpa a flag em HKCU (o `--enable` registra o consentimento) |
| `--connect-preview --selftest` | checks de codec, sub-rede, tabela, HKCU, identidade, pareamento, MITM, payload e TLS |
| `--connect-preview --smoke-ui --seconds 2` | abre a janela e fecha sozinha (usado pelo `build.ps1`) |
| `--connect-preview --seconds 15 --json diag.json [--consent]` | descoberta sem janela + diagnóstico |
| `--connect-doctor [--no-open]` | relatório de portas, identidade, pares e opções (grava em `%TEMP%` e abre) |
| `--connect-preview --seconds 15 --consent --target 192.168.0.9:47653` | destino explícito em vez do broadcast |

### Fase 1: identidade, TLS e pareamento

Cada instalação tem uma chave **ECDSA P-256** própria (contêiner de chave do Windows, descritor
cifrado por DPAPI em `%LocalAppData%\SysGuard\Connect\identity`). O **ID** é o SHA-256 do SPKI — é o
que o outro dispositivo vê como fingerprint e o que fica pinado no pareamento.

O agente que está escutando (`--connect-agent` ou o autostart) **anuncia sozinho** enquanto o serviço
está de pé, e a janela reaproveita essa mesma descoberta em vez de abrir outra. Sem isso, um par com
autostart ficaria invisível até alguém abrir a janela.

A descoberta de produção é **DNS-SD** (`_guardion-connect._tcp.local.`, PTR/SRV/TXT/A no grupo
224.0.0.251) e o broadcast da prévia continua como diagnóstico; a janela de Dispositivos tem a caixa
"Usar DNS-SD (mDNS)" (persistida em HKCU). O TXT leva versão, capacidades e o ID público, só para a tela
dizer "já pareado" — nada disso autentica.

A sessão entre dois dispositivos é **TLS 1.2/1.3** com o certificado dessa identidade validado por pin
do SPKI (certificado desconhecido só é aceito dentro da janela de pareamento, nunca fora dela), mais um
**handshake assinado** em três mensagens que prova posse da chave dos dois lados sobre o mesmo
transcript. O pareamento mostra um **código de 6 dígitos (SAS)** derivado das duas identidades e dos
dois nonces: só pina quando os dois lados confirmam o mesmo código. Nenhum payload (clipboard, arquivo,
input) passa antes disso, e parear não autoriza nada — as quatro autorizações nascem desligadas.

> O TLS servidor exige chave persistida no keystore do usuário. Em ambiente onde o keystore é somente
> leitura (sandbox de desenvolvimento), a identidade cai para chave efêmera, o agente não sobe e o
> selftest mostra `SKIP TLS: sem keystore...`; o resto continua validado. Na máquina normal o check de
> TLS roda.

**Arquivos (Fase 4):** com o link conectado e o par selecionado em **Pares autorizados**, use
**Enviar arquivo...**; o receptor precisa da caixa **Receber arquivos (Downloads)** ligada e aceita o
arquivo para `Downloads` (nome saneado, colisão com " (1)", hash conferido antes de publicar). O
histórico fica em `%LocalAppData%\SysGuard\Connect\transfers.jsonl`.

O link com um par pinado (botão **Conectar (heartbeat)** na janela de Dispositivos) mantém PING/PONG a
cada 5 s e reconecta com backoff de 0,5 s até 30 s; a coluna **Link** mostra o estado. Revogar o par
para o link na hora.

**Uso com dois PCs (Fase 1):** abra **Dispositivos** nos dois (menu da bandeja ou
`--connect-agent`), deixe a descoberta ligada, clique em "Abrir janela de pareamento" no PC que vai
aceitar e em "Parear com o selecionado" no outro. Compare o código de 6 dígitos nas duas janelas e
confirme. Parear não autoriza input, clipboard nem arquivos: as quatro autorizações continuam
desligadas e a sessão serve só para parear nesta fase.

Códigos de saída do modo sem janela: `0` rodou, `1` falha, `10` prévia desligada ou sem
consentimento. `--consent` autoriza só aquela execução (e tenta registrar em HKCU quando possível).

Para conferir em dois computadores: em cada um, `--connect-preview --enable` e depois
`--connect-preview --seconds 20 --json %TEMP%\connect-<pc>.json`; cada JSON deve listar o outro em
`peers`. Na primeira escuta o Windows pode pedir permissão de firewall para o `SysGuard.exe` — a
prévia **não** eleva e **não** cria regra nenhuma (em produção a regra nasce no instalador, §5.1 do
plano).

O que a prévia **não** faz: pareamento, TLS, clipboard, arquivos, input, app Android e reconexão
automática. Não ative em rede pública.

## Desenvolvimento

Projetos em `tools/` (fora da solução do Dynamic Island, de propósito):

- `src/SysGuard/` — app (WinForms mínimo + dois hosts de serviço + P/Invoke).
- `tools/SysGuard.Tests/` — testes unitários; roda com `dotnet test DynamicIsland.slnx` (junto com as outras suítes) fora do sandbox, ou
  `dotnet run --project tools/SysGuard.Tests` (runner próprio para ambientes restritos).

Publicar o exe:

```powershell
pwsh -NoProfile -File src/SysGuard/build.ps1
# ambiente sem internet/SSL, usando o cache local do NuGet:
pwsh -NoProfile -File src/SysGuard/build.ps1 -Offline
```

O script roda os testes, publica `win-x64` self-contained single-file, roda o selftest do exe e
copia o resultado para `release-out/SysGuard/SysGuard.exe`. `SysGuard.exe --selftest` valida lista,
hosts (inclusive os blocos anti-DoH e do Angry), senha, troca de senha local, remoção forçada,
políticas (sem YouTube Restricted Mode e com limpeza dos valores legados), DNS Adult, títulos,
detectores de VPN, recuperação do SCM, vigia mútuo, a troca do exe com a imagem antiga em uso
(atualização), o bloqueio fixo do X/Twitter e o pipe de controle (este último é pulado em processos
de integridade baixa, como sandbox de desenvolvimento).

### Teste ponta a ponta (máquina real, terminal elevado)

`verify-install.ps1` instala em silêncio com uma senha de teste, confere os dois serviços, recovery,
hosts, DNS, políticas, autostart e pipe; verifica que **remoção forçada e `--reset` sem a senha são
recusados** e que **parar o serviço principal (`sc stop`) não desliga a proteção** (o vigia religa);
e desinstala no final:

```powershell
pwsh -NoProfile -File src/SysGuard/verify-install.ps1 -Password "teste-123456"
```

Ele mexe de verdade no Windows da máquina onde roda (é o teste de instalação). Em caso de falha no
meio, o comando no bloco `.DESCRIPTION` do script limpa a máquina com a senha de teste.

Modos de automação do exe (sem interface; requerem administrador para instalar/forçar remoção):

- `--setup --silent --password <base64>` — instala com senha nova (recusa se já existe senha).
- `--setup --silent --password <base64> --reset --current-password <base64>` — troca a senha
  existente; **exige a senha atual** (sem ela, código 5 e nada muda).
- `--uninstall --silent --password <base64>` — desinstala pelo pipe (serviço no ar).
- `--force-uninstall --silent --password <base64>` — recuperação com o serviço fora; valida a senha
  direto no `config.dat` antes de qualquer mudança.
- `--status --silent` — códigos: 0 protegido, 5 degradado, 3 desprotegido, 4 indisponível.
- `--pipetest --silent` — valida o canal de controle.
- `--selftest` — diagnóstico interno do exe (inclui os checks do Guardion Connect).
- `--connect-preview [--enable|--disable|--selftest|--smoke-ui|--identity|--peers]` — prévia de
  descoberta do Guardion Connect (UDP 47653, sem TLS). `--seconds N --json arquivo [--consent]
  [--target ip:porta] [--port N] [--interface nome]` roda sem janela e exporta o diagnóstico.
