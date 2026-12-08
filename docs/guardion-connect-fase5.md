# Guardion Connect — Fase 5: autostart e limpeza de início

**Data:** 01/12/2026 · **Base:** Fases 0, 1, 2 (base + sessão), 3 e 4 entregues · **Plano:** §5
(autostart, recuperação), §11 (gate da Fase 5)

Primeiros dois itens da Fase 5, os que não dependem de decisão de UI: **autostart em HKCU** e
**limpeza de início** do staging. Nada aqui apaga arquivo publicado — só temporário e parcial vencido.

---

## 1. O que foi entregue

### 1.1 Autostart (`Connect/Core/Autostart.cs`)

`AutostartManager` grava o valor `SysGuardConnect` em
`HKCU\Software\Microsoft\Windows\CurrentVersion\Run` com o comando:

```
"C:\caminho\com espaço\SysGuard.exe" --connect-agent --autostart
```

- o caminho vai **sempre entre aspas** (espaço no diretório é o que quebra autostart) e aspas já
  existentes não são duplicadas;
- `IsEnabled` só é true quando o valor aponta para **este** executável e argumentos; valor apontando
  para outro caminho é `IsStale` (caso clássico de app movido/atualizado) e o "ligar" corrige;
- `WindowsAutostartStore` trata `UnauthorizedAccessException`/`SecurityException` sem derrubar a UI;
  `MemoryAutostartStore` roda no teste e em ambiente sem HKCU gravável;
- na janela de Dispositivos, caixa **"Iniciar com o Windows"** — liga/desliga na hora e mostra o
  resultado no rodapé; falha de gravação volta o checkbox ao estado real.

### 1.2 Limpeza de início (`Connect/Files/ConnectStartupCleanup.cs`)

Roda no início do agente (e pode ser chamada por qualquer modo; `--no-cleanup` desliga):

- **parcial vencido** com sidecar: delegado ao `PartialTransferStore.CleanupExpired()` (TTL 24 h),
  que apaga `.part` e sidecar juntos;
- **`.part` órfão** (sem sidecar) com mais de 24 h: apagado — é resto de transferência antiga ou de
  versão anterior;
- **pasta de staging temporária** com mais de 24 h: apagada;
- parcial **válido** (com sidecar dentro do TTL) **não** é tocado — é retomada em potencial;
- `includeDownloads: false` permite limpar só diretórios explícitos (usado no selftest, para não
  mexer nos Downloads reais durante a verificação).

---

### 1.3 Reoferta automática do envio (`TransferOutcome.Interrupted`)

O resultado de transferência ganhou **`Interrupted`** — distinto de `Failed`: queda de transporte dá
para retomar, erro de protocolo/hash não. `FileTransferDriver.SendWithRetryAsync` recebe um delegado
`connect(tentativa)` e:

- só repete quando o resultado é `Interrupted` (recusa, cancelamento e erro de protocolo voltam na
  hora);
- entre tentativas espera o *backoff* e pede um **canal novo** — o receptor retoma do parcial
  verificado, então o arquivo não recomeça do zero;
- o limite é 1..10 tentativas (`RetryOptions.MaxAttempts`).

Na janela de Dispositivos, "Enviar arquivo..." usa o delegado com o link: espera o link voltar, toma o
canal com `TryBeginExclusive` (via `LeasedTransport`, que devolve o canal ao heartbeat só no
`Dispose`) e reoferece o mesmo arquivo.

### 1.4 Pausa em aplicativo de tela cheia

[GamePauseMonitor](../tools/SysGuard/Connect/Desktop/GamePauseMonitor.cs) amostra a janela em
primeiro plano a cada 2 s e usa [FullscreenDetector](../tools/SysGuard/Connect/Desktop/FullscreenDetector.cs)
(regra pura): só conta como tela cheia quando o retângulo cobre **um monitor inteiro** (tolerância de
2 px), a janela está visível e a classe não é shell (`Progman`, `WorkerW`, barra de tarefas).

- **duas amostras seguidas** para pausar (alt-tab não pisca) e **uma** para retomar;
- pausado: o clipboard do Connect não transmite (a política vira `Enabled=false`) e o controle remoto é
  recusado com motivo próprio — o **link continua de pé**, então volta sozinho ao fechar o jogo;
- **captura forçada (Shift):** com Shift pressionado na travessia, o `ENTER` leva `force` e o destino
  aceita mesmo pausado por até **10 s** (`ConnectAgent.ForcedCaptureDuration`). É o escape para o caso
  em que o outro PC está em tela cheia e você não tem teclado/mouse nele: entra, sai da tela cheia e o
  controle volta ao normal. A força não contorna pareamento, autorização, epoch nem o "Aceitar controle
  remoto" desligado, e expira sozinha (o receptor solta o que injetou);
- o agente expõe `IsPaused` e o monitor só é criado quando clipboard ou input estão em uso.

### 1.5 Indicador de pausa na janela

A janela de Dispositivos mostra **"● pausado (tela cheia)"** em laranja enquanto o `GamePauseMonitor` está
pausado — o usuário entende por que o clipboard parou sem pensar que o Connect caiu. Um timer de 1 s só
lê `IsPaused`; nada é feito em segundo plano além disso.

### 1.6 Menu de contexto do Explorer
(ShellIntegration)(../tools/SysGuard/Connect/Core/ShellIntegration.cs) grava
`HKCU\Software\Classes\*\shell\GuardionConnect` — **só HKCU, sem admin** — com o rótulo "Enviar pelo
Guardion Connect" e o comando:

    "C:\...\SysGuard.exe" --send "%1"

- o caminho vai entre aspas (espaço no diretório) e `%1` também, senão o Explorer quebra em nomes com espaço;
- `IsStale` detecta entrada apontando para outro executável (app movido/atualizado) e o "ligar" corrige;
- **`--send "<arquivo>"`** abre a janela de Dispositivos com o arquivo **já selecionado**: o botão
  "Enviar arquivo..." usa esse caminho uma vez, sem abrir o diálogo;
- botão **"Explorer: ligado/desligado"** na janela alterna a entrada, com o resultado no rodapé.

A entrada só aparece no menu depois de o Explorer recarregar as associações (costuma ser imediato; em
caso de teimosia, `ie4uinit.exe -show`).

## 2. Evidência

| Verificação | Resultado |
|---|---|
| Suíte (`SysGuard.Tests`) | **706 passaram, 0 falharam** |
| `--connect-preview --selftest` | **42/42 OK** (inclui a pausa em tela cheia) |
| Comando do autostart | caminho com espaço sai entre aspas; aspas existentes não duplicam |
| Valor apontando para outro caminho | `IsEnabled=false`, `IsStale=true`; reativar corrige |
| Desligar sem nada gravado | não é erro |
| `.part` órfão com 2 dias | removido; `.part` novo preservado |
| Queda no meio | envio reoferece, receptor retoma do parcial e o arquivo final bate com a origem |
| Tela cheia | janela cobrindo o monitor pausa em 2 amostras; maximizada com barra não pausa |
| Indicador | janela mostra "pausado (tela cheia)" enquanto o monitor está pausado |
| Menu do Explorer | comando com aspas em caminho e `%1`; instalar/desinstalar/obsoleto cobertos |
| `--send` | arquivo existente abre a janela pré-selecionada; inexistente devolve erro limpo (rc=1) |
| Shell | `Progman`/`WorkerW`/barra de tarefas nunca pausam |
| Recusa | **não** repete (uma única tentativa) |
| `MaxAttempts=1` | devolve `Interrupted` sem segunda tentativa |
| Sem canal | duas tentativas, resultado `Interrupted` |
| `.part` com sidecar válido | preservado (é retomada) |
| Parcial vencido pelo TTL | removido junto com o sidecar |
| Pasta de staging com 3 dias | removida; pasta recente preservada |
| Diretório inexistente | devolve 0, sem exceção |

---

## 3. O que falta na Fase 5

1. **Menu de contexto do Explorer** ("Enviar pelo Guardion Connect") — exige gravar
   `HKCU\Software\Classes\*\shell` e um pequeno host; o sandbox não escreve HKCU, então fica para
   validação na máquina real.
2. **Validar o menu no Explorer real** (o código está pronto; no ambiente do agente HKCU é somente leitura).
   de um caminho de IPC para o app já aberto.
   no rodapé e deixar o usuário cancelar.
4. **UI final**: estado por par (link, clipboard, input), notificações e o modo real de input com
   confirmação.
