# Guardion Connect — Fase 3: clipboard de texto (núcleo)

**Data:** 01/12/2026 · **Base:** Fases 0, 1, base da 2 e 4 entregues · **Plano:** §7 (clipboard),
§5.3 (mensagens), §10 (gate da Fase 3)

Entreguei o que decide **o que pode sair** e **o que pode entrar**: as mensagens do clipboard, o filtro
de privacidade e as regras de eco/ordem/cópia local. O watcher do Windows e a ligação com o agente vêm
na próxima etapa — nada aqui lê o clipboard do usuário.

---

## 1. O que foi entregue

### 1.1 Mensagens (`Connect/Clipboard/ClipboardProtocol.cs`)

`CLIP_OFFER` (id, formato, bytes, hash, prévia curta), `CLIP_INLINE` (texto), `CLIP_GET`/`CLIP_DATA`,
`CLIP_ACK` e `CLIP_CLEAR`. Limites alinhados com a captura existente: **20.000 caracteres** por texto
inline (o mesmo teto da ilha — acima disso o texto chegaria truncado), 2 MiB por item anunciado, prévia
de 80 caracteres, id alfanumérico até 64, hash SHA-256 sempre em hex. Formato desconhecido, id inválido
e hash curto são recusados. `HashText` dá o id de conteúdo usado no dedupe.

### 1.2 Filtro de privacidade (`ClipboardPrivacyFilter`)

Bloqueia, nesta ordem: recurso desligado → **marcador de exclusão**
(`ExcludeClipboardContentFromMonitorProcessing`, típico de gerenciador de senha) → **marcador de
segredo** (`CanIncludeInClipboardHistory=0` / `CanUploadToCloudClipboard=0`) → **aplicativo pausado**
pelo usuário → clipboard vazio → **acima do limite** (recusa em vez de truncar) → formato ainda não
suportado (imagem sem texto, fase 6). Devolve um resultado nomeado, com descrição para a UI.

### 1.3 Eco, ordem e cópia local (`ClipboardSyncState`)

- **Eco**: depois de escrever no clipboard um item vindo do par, o evento do watcher com o mesmo hash é
  `SuppressEcho` — não volta para a rede.
- **Duplicado**: o mesmo item já transmitido é `SuppressDuplicate` (o watcher dispara mais de uma vez).
- **Ordem**: contador lógico por origem; item com contador ≤ ao último aplicado é `IgnoreOutOfOrder`.
- **Cópia local recente ganha**: se o usuário copiou algo nos últimos **2 s**, um item remoto que chegue
  é `KeepLocalCopy` — pacote atrasado não sobrescreve o clipboard local.
- Estado guarda **só hashes**, nunca conteúdo, e `Reset()` limpa tudo (revogação/desligar).

### 1.4 Watcher do Windows (`WindowsClipboardWatcher` + `ClipboardFormatClassifier`)

- **Listener por evento**, não polling: janela de mensagens (`HWND_MESSAGE`, classe `STATIC`) numa
  thread STA própria com `AddClipboardFormatListener`; `WM_CLIPBOARDUPDATE` vem para o `WndProc`,
  `WM_APP+1` desliga e fecha a janela. Nada de laço de 100 ms consumindo CPU.
- **Só lê**: `OpenClipboard` com retry curto (o clipboard pode estar aberto por outro processo no
  instante do evento), `EnumClipboardFormats`, `CF_UNICODETEXT` via `GlobalLock`, `CloseClipboard`.
  **Nenhuma chamada de escrita** no clipboard existe no arquivo.
- `ClipboardFormatClassifier` (puro) decide os marcadores a partir da lista de formatos e dos DWORDs:
  `ExcludeClipboardContentFromMonitorProcessing`, `Clipboard Viewer Ignore`,
  `CanIncludeInClipboardHistory=0` e `CanUploadToCloudClipboard=0`.
- `ForceUpdate()` existe só para teste/selftest: posta o mesmo `WM_CLIPBOARDUPDATE` sem tocar no
  clipboard, o que prova listener, despacho, leitura e marcadores sem alterar a área de transferência
  do usuário.

### 1.5 Ponte com o par (`ClipboardBridge` + `ClipboardWriter`)

- **`ClipboardBridge`** liga o watcher ao par com três delegates (política, envio, escrita) — é pura em
  relação ao Windows, então o teste cobre cada regra sem tocar na área de transferência. No sentido de
  saída: filtro → hash → dedupe/eco → `CLIP_INLINE` para as sessões autorizadas. No sentido de entrada:
  autorização do par → política ligada → ordem/duplicado/cópia local → escreve e marca aplicado.
- **`ClipboardWriter.TrySetText`** é a única escrita no clipboard do sistema: `GlobalAlloc` +
  `SetClipboardData(CF_UNICODETEXT)`, com retry e liberação de memória em todo caminho de falha. Só é
  chamado quando um par **autorizado** envia um item.
- **Agente**: `ConnectAgent` aceita `Func<ClipboardPolicy>`; liga o watcher em `Start` (e em
  `RefreshClipboardWatcher()` quando o usuário muda a opção), transmite `CLIP_INLINE` só para sessões
  cujo `PeerRecord.Authorizations.Clipboard` está ligado e trata `CLIP_INLINE` recebido pela ponte.
- **Janela de Dispositivos**: caixa **"Clipboard do Connect"** (desligada por padrão, gravada em HKCU)
  e botão **"Clipboard: ligado/desligado"** por par — parear continua não autorizando nada.

## 2. Evidência

| Verificação | Resultado |
|---|---|
| Suíte (`SysGuard.Tests`) | **557 passaram, 0 falharam** (eram 496; +61 desta fase) |
| `--connect-preview --selftest` | **35/35 OK** (6 novos: mensagens, privacidade, eco/ordem, watcher, marcadores e ponte) |
| Ponte, saída | texto permitido sai uma vez; marcador privado, recurso desligado e texto acima do limite **não saem** |
| Ponte, entrada | aplica só com autorização do par; recusa sem autorização, com recurso desligado, repetido e fora de ordem |
| Escrita no clipboard | falha é reportada e o item **não** é marcado como aplicado |
| Watcher | `Start` → `IsListening`; `ForceUpdate` chega no handler; `Stop` desliga; sequência do clipboard **não muda** (não escrevemos) |
| Leitura | `ReadCapture` nunca lança; devolve erro nomeado quando o clipboard está ocupado |
| Texto no limite | 20.000 caracteres passa; 20.001 é recusado (não truncado) |
| Marcadores | exclusão, segredo, app pausado e recurso desligado bloqueiam o envio |
| Eco | item aplicado não volta para a rede |
| Fora de ordem | contador repetido/atrasado é ignorado por origem |
| Cópia local | item remoto dentro dos 2 s é descartado em favor do local |

Testes novos cobrem também: ida e volta com acentuação/tabulação, id com hífen, hash inválido,
formato desconhecido na oferta, prévia truncada, `CLIP_GET`/`ACK`/`CLEAR`, os seis tipos registrados no
frame codec e **nunca** permitidos antes do pareamento.

---

## 3. O que falta para o gate da Fase 3

O plano pede: *"1.000 cópias sem eco; conteúdo privado nunca transmitido; concorrência não perde cópia
local; texto Android funciona focado"*. Já coberto pela lógica: privacidade, eco, ordem e concorrência.
Falta:

1. **Ligação com o agente**: oferecer no `ServeSessionAsync` quando o clipboard muda (CLIP_OFFER/INLINE),
   aplicar no clipboard local e confirmar; pausa ao bloquear a sessão e ao revogar o par. O watcher está
   pronto e **não** está iniciado por nenhum caminho automático.
3. **UI**: interruptor do clipboard, aviso de privacidade, pausa por aplicativo, indicador de origem e
  horário do último item.
4. **Android**: botão "Copiar último" / "Enviar meu texto" no app (fase do lado móvel).
5. Teste de 1.000 cópias — só com a máquina em uso controlado, porque mexe no clipboard real.

Nada disso está ligado ainda: `Program.cs` não cria listener de clipboard e nenhum código chama
`OpenClipboard`.
