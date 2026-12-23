# SysGuard — Guardion Connect

Biblioteca hospedada pelo Dynamic Island. Hoje ela é só o **Guardion Connect** (arquivos, clipboard e controle
entre PCs da rede local); o nome do projeto e as pastas `SysGuard` foram mantidos para não perder identidade e
pareamentos já salvos.

**O bloqueador de rede (serviço, hosts, DNS e políticas de navegador) foi removido.** Instalações antigas são
limpas na abertura do app (`Legacy/LegacySysGuardRemoval.cs`, um pedido de administrador), ou manualmente com
`DynamicIsland.exe --remove-sysguard`.

## Guardion Connect (prévia de descoberta)

A Fase 0 do Guardion Connect entrega **só descoberta não autenticada** na rede local. Ela existe para
provar que dois computadores se veem antes de existir qualquer pareamento:

- `DynamicIsland.exe --connect-preview` abre a janela da prévia; o mesmo comando está no menu da bandeja
  (**Guardion Connect (prévia)...**) — esse item
  não depende do estado da proteção;
- a descoberta só começa depois que o usuário marca a caixa e aceita o aviso; a escolha fica em
  `HKCU\Software\SysGuard\Connect` (nunca HKLM);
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
`peers`. Na primeira escuta o Windows pode pedir permissão de firewall para o `DynamicIsland.exe` — a
prévia **não** eleva e **não** cria regra nenhuma (em produção a regra nasce no instalador, §5.1 do
plano).

O que a prévia **não** faz: pareamento, TLS, clipboard, arquivos, input, app Android e reconexão
automática. Não ative em rede pública.

## Desenvolvimento

Testes: `dotnet test tools/SysGuard.Tests`.
