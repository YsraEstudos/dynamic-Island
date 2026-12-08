# Guardion Connect — Fase 2: base do motor de mouse e teclado

**Data:** 01/12/2026 · **Base:** Fases 0 e 1 entregues (`docs/guardion-connect-fase0.md`,
`docs/guardion-connect-fase1.md`) · **Plano:** §6 (§6.1 captura/layout, §6.2 latência), §5.3 (input)

Esta é a **parte verificável sem mexer no desktop**: geometria de monitores, detecção de borda,
máquina de estados da captura, registro do que foi injetado e os payloads de input. O hook
(`WH_MOUSE_LL`/`WH_KEYBOARD_LL`), o `SendInput` e o gate "100 desconexões sem tecla presa" **não**
foram implementados — dependem de dois PCs reais e de autorização para testar input na máquina.

---

## 1. O que foi entregue

### 1.1 Geometria de monitores (`Connect/Input/Geometry`)

- [DisplayLayout](../tools/SysGuard/Connect/Input/Geometry/DisplayLayout.cs): enumera com
  `EnumDisplayMonitors` + `GetMonitorInfoW` (MONITORINFOEX) + `GetDpiForMonitor`, com
  `PixelRect` em **pixels físicos** e suporte a **coordenadas negativas** (monitor à esquerda do
  primário). `Create(...)` é puro para o teste montar offsets, lacunas e alturas diferentes.
- Vizinho de borda só existe quando os retângulos **se encostam** e há sobreposição real
  (`HasNeighborOn`/`NeighborOn`). Monitor sozinho não dispara captura: o cursor não tem para onde ir.
- [EdgeGeometry](../tools/SysGuard/Connect/Input/Geometry/EdgeGeometry.cs): detecta a travessia na
  faixa configurada (`EdgeInsetPx`), calcula a fração **só no trecho compartilhado** com o vizinho,
  prende a fração longe dos cantos (`CornerMargin = 4%`), mapeia a posição de entrada no monitor de
  destino (sai pela direita de A, entra pela esquerda de B) e converte para fração 0..1 usada no fio.

### 1.2 Máquina de captura (`Connect/Input/CaptureController.cs`)

`Local → EnterPending → Remote → ReturnPending → Local` + `EmergencyRelease` de qualquer estado.
Regras que o código faz valer:

- **só suprime depois do ACK** (`ENTER_ACK`); enquanto espera, o ponteiro continua local;
- **sem ACK** em `EnterTimeout` (250 ms) a captura é abandonada e nada é suprimido;
- **heartbeat** saudável é pré-requisito: sem PONG em `HeartbeatTimeout` (6 s) o controle é devolvido
  na marra com `RELEASE_ALL`;
- retorno pela borda de entrada (`ReturnThreshold`) devolve o controle;
- **histerese** (tempo + distância): depois de devolver, a borda fica desarmada até o ponteiro se
  afastar `HysteresisPx` ou passar `Hysteresis`;
- sem relógio interno: o tempo vem do chamador, então o teste cobre cada regra sem dormir.

### 1.3 Só as teclas que nós injetamos

[InjectedInputState](../tools/SysGuard/Connect/Input/InjectedInputState.cs) registra teclas
(scancode + flag extended) e botões pressionados **pela sessão** e monta o `RELEASE_ALL` a partir
disso. Teclas físicas do usuário nunca entram na lista — soltar o que não foi injetado seria pior que
deixar uma tecla presa.

### 1.4 Payloads de input (`Connect/Input/InputProtocol.cs`)

`MOVE_BATCH` (epoch + seq + até **64** pontos em 0..1), `BUTTON`, `KEY`, `WHEEL`, `RELEASE_ALL`,
`INPUT_HEARTBEAT`. Validação antes de usar: contagem de pontos, coordenada finita em 0..1, scancode
1..255, botão 0..4, delta de roda limitado. Os nove tipos foram registrados em
`ConnectKinds`/`ConnectFrameCodec.KnownKinds` e **nunca** passam antes do pareamento
(`IsAllowedBeforePairing` continua fechado; `IsInputKind` marca o grupo).

---

### 1.5 Sessão de input (receptor e emissor)

[InputReceiver](../tools/SysGuard/Connect/Input/InputReceiver.cs) e
[InputSender](../tools/SysGuard/Connect/Input/InputSender.cs) conduzem o controle pelo canal autenticado,
falando só com a abstração [IInputSink](../tools/SysGuard/Connect/Input/InputReceiver.cs) (a produção usa
`SendInput`; o teste usa `RecordingInputSink`):

- **emissor**: `ENTER{epoch,x,y}` → espera `ENTER_ACK` (sem ACK o controle **não** fica ativo), envia
  `MOVE_BATCH`/`BUTTON`/`KEY`/`WHEEL`, devolve com `LEAVE` e solta tudo com `RELEASE_ALL` na emergência;
- **receptor**: valida epoch (recusa e responde `accepted=false`), descarta bloco de epoch antigo ou
  sequência repetida, injeta na ordem recebida e **sempre** chama `ReleaseAll()` ao sair — por `LEAVE`,
  `RELEASE_ALL`, erro de protocolo, cancelamento ou queda do canal. Tecla presa é o pior resultado
  possível, então a soltura não depende de mensagem chegando.
- `PING` do heartbeat é respondido nos dois lados, então o link continua pulsando durante o controle.

### 1.6 Lado Win32: `SendInput` e ganchos

[Win32InputSink](../tools/SysGuard/Connect/Input/Win32/Win32InputSink.cs): move em coordenadas
absolutas do desktop virtual (0..65535), botões por flag, **teclas por scancode** (não por caractere,
para não depender do layout) e roda. Todo input sai com `dwExtraInfo` próprio (`GCON`), e
`ReleaseAll` solta só o que a instância pressionou. Tem modo **dry-run**: monta o evento e não chama
`SendInput`.

[InputHookThread](../tools/SysGuard/Connect/Input/Win32/InputHookThread.cs): `WH_MOUSE_LL` e
`WH_KEYBOARD_LL` numa thread com laço de mensagens (exigência da plataforma), com as delegacias vivas
em campos para o GC não coletar o callback. O callback devolve `1` para engolir — mas o **padrão é
dry-run**, em que nada é engolido, e eventos com a marca de injetado são ignorados para não haver eco.
[InputCoordinates](../tools/SysGuard/Connect/Input/InputCoordinates.cs) é a conta pura de normalização.

### 1.7 Coordenador (gancho → controlador → sessão)

[InputCoordinator](../tools/SysGuard/Connect/Input/InputCoordinator.cs) fecha o fluxo: o callback do
gancho só atualiza a máquina de estados, decide engolir e **enfileira** o evento; uma tarefa separada
conversa com a rede — o gancho nunca bloqueia (o Windows remove hook lento) e a ordem é preservada.

- **travessia**: `OnPointerMoved` no `CaptureController`, `ENTER` com a fração da borda e, só depois do
  ACK, `Remote` e supressão;
- **movimento**: delta em pixels convertido por `delta / largura_do_monitor_de_destino`, acumulado e
  limitado a 0..1 — sem salto quando a borda é cruzada;
- **tecla de escape** (Ctrl+Alt+Pause, detectado no próprio gancho): `EmergencyRelease` na hora, solta
  tudo no outro lado e destrava o local;
- **tempo**: `TickAsync` devolve o controle quando o heartbeat passa de 6 s (e a UI chama a cada ~100 ms).

### 1.8 Recepção no agente e autorizações

O agente trata `ENTER` no laço de sessão: `InputGate` decide (recurso ligado nesta máquina, par pinado,
par com autorização de **input**, epoch novo), responde `ENTER_ACK` com o motivo da recusa e, quando
aceita, injeta pelo `Win32InputSink` via `InputReceiver` até `LEAVE`/`RELEASE_ALL`/erro — soltando tudo
em qualquer saída. `--input-dry-run` mantém a injeção em modo diagnóstico.

Na janela de Dispositivos: caixa **"Aceitar controle remoto"** (padrão desligado) e botão
**"Autorizações..."**, que abre as quatro capacidades do par (controle remoto, clipboard, enviar
arquivos, receber arquivos) — parear continua não autorizando nada.

### 1.9 Lado emissor na UI

Botão **"Controlar o outro PC"** na janela de Dispositivos: pede confirmação (o texto explica que o
mouse e o teclado passam a agir na outra máquina ao cruzar a borda), empresta o canal do link
(`LeasedTransport`), liga `InputCoordinator` + `InputHookThread` e um timer de 100 ms que chama
`TickAsync` (heartbeat perdido solta tudo). O botão vira **"Parar controle"**, o `Ctrl+Alt+Pause`
solta na hora e fechar a janela encerra o controle.

### 1.10 Maratona de desconexões (gate da fase, em simulação)

Três testes de fadiga, **100 ciclos cada**, com teclas e botões pressionados **sem soltar** antes de
terminar a sessão:

- **canal derrubado** (sem `LEAVE`/`RELEASE_ALL`): o receptor tem que soltar sozinho;
- **devolução limpa** (`LEAVE`): solta e para de controlar;
- **emergência** (`RELEASE_ALL`): solta sem esperar resposta.

Em todos: `ReleaseAllCount >= 1`, `HeldKeys == 0`, `HeldButtons == 0` e `IsControlling == false` — 300
sessões, nenhuma tecla presa. É a prova em software do gate; o teste em dois PCs reais continua sendo
necessário para latência e hardware.

## 2. Evidência

| Verificação | Resultado |
|---|---|
| Suíte (`SysGuard.Tests`) | **671 passaram, 0 falharam** |
| `--connect-preview --selftest` | **44/44 OK** |
| Monitores reais nesta máquina | 2 monitores, virtual `0,0 3840x1080` (DISPLAY1 1920x1080 + DISPLAY7 1920x1080) |
| Travessia sintética | borda direita de A → fração 0,5 → ponto dentro de B |
| Sessão de input | ENTER→ACK ativa; teclas/botões injetados na ordem; LEAVE/erro soltam tudo (release-all ≥ 1) |
| Ganchos (dry-run) | instalam e removem sem engolir evento (`SuppressedEvents == 0`) |
| Coordenador | atravessa a borda, suprime só em `Remote`, move por delta e satura em 1 |
| Escape | Ctrl+Alt+Pause devolve o controle e o outro lado solta tudo |
| Gate | recusa desligado, sem pin, sem autorização e epoch repetido — cada um com motivo nomeado |
| Sessão remota | `ENTER` aceito injeta pelo sink e encerra soltando tudo no `LEAVE` |
| Maratona | 300 sessões (100 quedas, 100 LEAVE, 100 emergências) sem tecla presa e sem continuar controlando |
| Heartbeat perdido | `Tick` após 10 s solta tudo e volta ao local |
| Sink (dry-run) | move/tecla/botão/roda não tocam no desktop e o estado acompanha a soltura |
| Epoch antigo | bloco com epoch anterior é descartado sem mexer no cursor |
| Captura | `EnterPending` não suprime; ACK liga supressão; sem ACK volta a `Local`; heartbeat perdido → `RELEASE_ALL` |
| Histerese | travessia bloqueada por tempo **e** por distância; rearma ao afastar 40 px |
| `RELEASE_ALL` | só teclas/botões injetados, tecla estendida distinta, `TakeReleaseAll` limpa |

Testes novos cobrem também: offsets negativos, lacuna entre monitores, monitores empilhados, alturas
diferentes (fração só no trecho compartilhado), canto preso pela margem, mapeamento nos quatro lados,
coordenada sempre dentro do destino, lotes inválidos/JSON inválido e limites de cada payload.

---

## 3. O que falta para o gate da Fase 2

O plano pede: *"nenhum stuck key em 100 desconexões simuladas; hotkey local e lease funcionam; sem
acesso UAC; testado em dois PCs reais"*. Falta:

1. **Teste do controle em dois PCs reais** (latência, hardware e o gate final da fase).
2. **Injeção** (`SendInput`) com scancodes, `dwExtraInfo` próprio para ignorar eco, e liberação de
   `ClipCursor`/cursor no `finally`;
3. **Lease** no destino (o outro lado libera sozinho se o heartbeat sumir) e a tecla de escape fixa
   (Ctrl+Alt+Pause configurável) ligada a `EmergencyRelease`;
4. **Teste em dois PCs reais** e as 100 desconexões — só com o usuário presente, porque injetar input
   na máquina em uso atrapalha o trabalho dele.

Enquanto isso, nada de input é instalado no sistema: `Program.cs` não tem hook, não há `SendInput` no
código e a janela de Dispositivos não liga captura.
