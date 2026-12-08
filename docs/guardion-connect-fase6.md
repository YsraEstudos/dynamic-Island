# Guardion Connect — Fase 6: clipboard de imagem

**Data:** 01/12/2026 · **Base:** Fase 3 (texto) entregue · **Plano:** §10 (Fase 6: clipboard rico)

Print, captura de tela e imagem copiada agora atravessam o Connect — no mesmo canal autenticado, com o
mesmo filtro de privacidade e o mesmo controle de eco/ordem do texto.

---

## 1. O que foi entregue

### 1.1 Protocolo (`ClipboardProtocol`)

`CLIP_INLINE` passou a aceitar `format:"png"`: o PNG vai embutido em base64 com `sha256` do **arquivo**
(não do texto), teto de **2 MiB** por imagem (o mesmo de `CLIP_OFFER`). `BuildInlineImage` /
`TryParseInlineImage` validam id, hash e base64; texto e imagem não se confundem — cada parser recusa o
payload do outro.

### 1.2 Captura e filtro

- `ClipboardCapture` ganhou `ImagePng` (`HasImage`, `ImageLength`); leitura de texto continua igual.
- `ClipboardPrivacyFilter` agora **permite** imagem sem texto (antes era `UnsupportedFormat`) até
  `MaxImageBytes`; marcador de exclusão/segredo, aplicativo pausado e teto continuam bloqueando.
- `WindowsClipboardWatcher`: detecta `PNG`/`DeviceIndependentBitmap`/`CF_DIB`/`CF_BITMAP` e, quando não
  há texto, lê a imagem com `Clipboard.GetImage()` **na thread STA do watcher** (exigência do Windows),
  convertendo para PNG. Chamada de thread não-STA (teste) não tenta ler imagem.

### 1.3 Escrita e ponte

- `ClipboardWriter.TrySetImage` escreve a imagem numa thread STA própria (com timeout de 5 s).
- `ClipboardBridge`: item local sem texto vira `CLIP_INLINE` de imagem; item recebido tenta texto e, se
  não for, imagem — com autorização do par, política ligada, dedupe por hash do PNG e a mesma janela de
  cópia local.
- Histórico: só hashes e metadados; a imagem não é guardada em disco.

---

### 1.4 Texto rico (HTML e RTF)

- `CLIP_INLINE` com `format:"html"` ou `"rtf"`: o conteúdo vai em `text` (o próprio formato carrega os
  marcadores do Windows), teto de **512 KB** por item; `BuildRich`/`TryParseInlineRich` recusam formato
  errado, conteúdo vazio e acima do teto.
- O watcher lê `HTML Format` (UTF-8) e `Rich Text Format` (ASCII) por `RegisterClipboardFormat` +
  `GlobalLock`/`GlobalSize`, com teto antes de copiar a memória.
- **Precedência**: HTML > RTF > texto puro > imagem. Copiar de um navegador manda o HTML, que é o que
  preserva negrito, links e listas.
- Escrita por `ClipboardWriter.TrySetRich` em thread STA própria (mesmo padrão da imagem).
- O filtro ganhou `MaxRichChars` e conta conteúdo rico para o "não está vazio" — os marcadores de
  privacidade continuam bloqueando HTML igual bloqueiam texto.

### 1.5 Imagens grandes (oferta + blocos crus)

Imagem acima de **2 MiB** não entra mais em base64: a ponte chama `OfferClipboardImage`, que guarda o PNG
num cache curto (`ClipboardImageCache`, 4 itens/60 s) e anuncia `CLIP_OFFER` com bytes e hash. O par
responde `CLIP_GET`, o emissor manda a imagem em **blocos crus** (64 KiB) e a recepção confere tamanho e
SHA-256 antes de escrever no clipboard. Teto de **32 MiB**; acima disso é recusado com aviso.

A troca acontece dentro do laço da sessão, então nunca se mistura com uma transferência de arquivo que
esteja usando o mesmo canal de blocos.

## 2. Evidência

| Verificação | Resultado |
|---|---|
| Suíte (`SysGuard.Tests`) | **683 passaram, 0 falharam** |
| `--connect-preview --selftest` | **44/44 OK** |
| PNG 1x1 | ida e volta com o hash do arquivo; texto recusa o payload de imagem e vice-versa |
| Limite | 2 MiB + 1 é recusado na construção; base64 inválido é recusado na leitura |
| Filtro | imagem pequena permitida; gigante recusada; marcador privado bloqueia imagem |
| Ponte | imagem local sai como `CLIP_INLINE`/png; imagem remota é escrita; sem autorização não escreve |
| STA | leitura de imagem só na thread do watcher; chamada de teste não quebra |
| HTML/RTF | ida e volta com hash do conteúdo; texto puro não é confundido com rico |
| Precedência | com HTML e texto no clipboard, sai o HTML |
| Teto rico | 512 KB + 1 recusado; vazio recusado |
| Imagem grande | > 2 MiB vira `CLIP_OFFER` (nada embutido); até 32 MiB; acima recusado |
| Cache | guarda no máximo 4, consome ao pedir e expira em 60 s |

---

## 3. O que falta na Fase 6

1. **Android** (imagem e texto) e validação visual em dois PCs.
   dedicado, que ainda não existe.
3. **Android**: receber/enviar imagem no app móvel.
4. Validação visual em dois PCs (a lógica está coberta, o clipboard real não é tocado nos testes).
