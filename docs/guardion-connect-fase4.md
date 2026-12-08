# Guardion Connect — Fase 4: recebimento de arquivos (núcleo)

**Data:** 01/12/2026 · **Base:** Fases 0, 1 e base da 2 entregues · **Plano:** §8 (transferência),
§5.3 (mensagens de arquivo), §10 (gate da Fase 4)

Entreguei o lado que concentra o risco: **receber arquivo sem escapar da pasta, sem sobrescrever nada e
sem publicar arquivo parcial**. O envio, a retomada e o transporte dos blocos ficam para a próxima
etapa.

---

## 1. O que foi entregue

### 1.1 Nome remoto vira nome seguro (`Connect/Files/RemoteFileName.cs`)

- Último segmento de qualquer caminho (`C:\x\nota.txt`, `../../etc/passwd` → `nota.txt`, `passwd`);
- caracteres inválidos e de controle saem; ponto/espaço no fim saem (o Windows os ignora e o nome
  reservado deixaria de ser o esperado);
- **ADS recusado** (`nota.txt:stream`), nomes `.`/`..` recusados, nome vazio recusado;
- **nomes de dispositivo** (`CON`, `PRN`, `AUX`, `NUL`, `COM1-9`, `LPT1-9`, inclusive com extensão —
  a regra vale para o trecho antes do primeiro ponto) ganham prefixo `_`;
- truncamento em 255 caracteres **preservando a extensão**;
- colisão vira sufixo ` (1)`, ` (2)`, com a extensão no lugar.

### 1.2 Downloads resolvido pelo shell (`Connect/Files/KnownDownloads.cs`)

`SHGetKnownFolderPath(FOLDERID_Downloads)` em vez de presumir `%USERPROFILE%\Downloads` (o usuário pode
ter movido a pasta ou estar com OneDrive). Se a pasta não existir, é criada; se o shell falhar, cai para
o perfil e, em último caso, `%TEMP%` — nunca lança.

### 1.3 Staging e publicação atômica (`Connect/Files/StagingFile.cs`)

- O arquivo é escrito em `<Downloads>\.guardion-staging\<guid>.part`, criado com `CreateNew` (falha se
  já existir qualquer coisa no caminho, inclusive link) e na **mesma unidade** — rename é atômico;
- `TryCommit` força o disco (`Flush(flushToDisk: true)`) e reserva o nome com `File.Move(overwrite:
  false)`; colisão tenta o próximo sufixo, até 1000;
- antes de publicar, confere que o caminho resolvido está **dentro** da pasta de Downloads;
- qualquer saída que não seja commit apaga o `.part` e a pasta de staging quando fica vazia.

### 1.4 Recebimento com hash (`Connect/Files/IncomingTransfer.cs`)

- SHA-256 incremental enquanto escreve; teto local de 8 GiB e recusa de bytes além do tamanho
  declarado;
- só publica depois de conferir **tamanho e hash**; hash errado, arquivo curto, tamanho estourado ou
  cancelamento deixam `Failed`/`Canceled` e **nenhum arquivo final**.

### 1.5 Histórico (`Connect/Files/TransferHistoryStore.cs`)

JSONL em `%LocalAppData%\SysGuard\Connect\transfers.jsonl` com
`transferId, peerId, direction, fileName, size, verifiedBytes, state, startedAtUtc, finishedAtUtc,
localPath, errorCode`. Acrescenta em uma linha, rotaciona em 2 MiB, ignora linha corrompida ao ler e
devolve os mais recentes.

### 1.6 Envio e condução da transferência

- **[FileSender](../tools/SysGuard/Connect/Files/FileSender.cs)**: nome saneado, tamanho, **SHA-256
  calculado numa passada** e blocos de 16 KiB em ordem; recusa pasta, arquivo vazio e acima de 8 GiB;
  `IsSourceUnchanged` confere que a origem não mudou desde a oferta (pré-requisito da retomada).
- **[FileTransferDriver](../tools/SysGuard/Connect/Files/FileTransferDriver.cs)**: oferta → aceite →
  blocos → `FILE_END` → `COMMIT`. O emissor só considera concluído quando recebe `COMMIT`; qualquer
  falha manda `CANCEL` e o receptor apaga o `.part`. O receptor confere **transferId, índice e offset
  em cada bloco** (bloco fora de ordem derruba a transferência) e exige que o `FILE_END` bata com a
  oferta (total e hash). Os dois lados gravam no histórico (`incoming`/`outgoing`).

### 1.7 Mensagens (`Connect/Files/FileTransferProtocol.cs`)

`TRANSFER_OFFER` (manifesto com tamanho e hash), `TRANSFER_ACCEPT`/`TRANSFER_REJECT`, `CHUNK`
(cabeçalho: índice, offset, tamanho de 1 B a **1 MiB**), `FILE_END`, `COMMIT`, `CANCEL`. Teto de 8 GiB
por arquivo, transferId alfanumérico até 64 caracteres, hash sempre 64 hex. Os sete tipos foram
registrados no frame codec e **nunca passam antes do pareamento**.

---

### 1.8 Recebimento no agente e envio na janela

- **Agente**: `ServeSessionAsync` agora trata `TRANSFER_OFFER` — recusa quando o recebimento
  automático está desligado (ou o par não pinado), e quando aceita conduz o `ReceiveOfferedAsync` com
  prazo de 30 min. Responde PING (heartbeat do link) mesmo no meio de uma transferência.
- **Driver tolera heartbeat**: os laços de leitura ignoram `PONG` e respondem `PING`, então o link
  pode pulsar durante a transferência sem quebrar nada.
- **Link empresta o canal com exclusividade** (`TryBeginExclusive`): o heartbeat para, a transferência
  usa o canal, e ao terminar o lease devolve o canal ao heartbeat.
- **Janela de Dispositivos**: caixa **"Receber arquivos (Downloads)"** (gravada em HKCU), botão
  **"Enviar arquivo..."** (habilitado quando o par selecionado tem link conectado) e o andamento no
  rodapé; ao receber, a janela mostra o arquivo e o caminho e atualiza a lista.

[TransfersForm](../tools/SysGuard/Connect/Ui/TransfersForm.cs) lista o histórico (direção, arquivo,
tamanho, estado traduzido, quando e caminho local), com **Abrir arquivo**, **Abrir pasta**,
**Excluir registro**, **Limpar histórico** e **Atualizar**. Excluir registro **não apaga o arquivo** —
o teste garante que o arquivo continua no disco. `TransferHistoryStore.Remove` reescreve o JSONL
atomicamente (tmp + rename) e devolve `removed=false` quando o id não existe. Aberta pelo botão
**Transferências...** na janela de Dispositivos ou por `--connect-agent --transfers`.

### 1.9 Janela de Transferências

[TransfersForm](../tools/SysGuard/Connect/Ui/TransfersForm.cs) lista o histórico (direção, arquivo,
tamanho, estado traduzido, quando e caminho local), com **Abrir arquivo**, **Abrir pasta**,
**Excluir registro**, **Limpar histórico** e **Atualizar**. Excluir registro **não apaga o arquivo** —
o teste garante que o arquivo continua no disco. `TransferHistoryStore.Remove` reescreve o JSONL
atomicamente (tmp + rename) e devolve `removed=false` quando o id não existe. Aberta pelo botão
**Transferências...** na janela de Dispositivos ou por `--connect-agent --transfers`.

### 1.10 Retomada

[PartialTransferStore](../tools/SysGuard/Connect/Files/PartialTransferStore.cs) guarda o `.part` e um
sidecar com os **bytes verificados** na pasta de staging de Downloads, com chave `SHA-256(par|nome|
tamanho|hash)` — só retoma com o mesmo par e o mesmo manifesto, e expira em 24 h.

O aceite passou a carregar o `offset`: o receptor diz de onde quer começar, o emissor faz `seek` e
continua dali. Parcial só sobrevive quando o **transporte cai** (`KeepPartial`); erro de protocolo,
hash errado ou cancelamento apagam o parcial. Na retomada o receptor relê o `.part` para semear o
SHA-256 incremental (o estado do hash não é serializável) e confere o hash completo no fim.

### 1.11 Volumes

Testes de volume rodando pelo **mesmo caminho de produção** (staging, chunk, hash, commit):

- **20 MB**: ida e volta, SHA-256 do arquivo publicado igual ao da origem, staging limpo;
- **100 MB**: idem, 3,0 s no transporte em memória (6.400 blocos de 16 KiB);
- **50 arquivos pequenos** em sequência: nenhum erro, nenhum resto em staging, 50 arquivos publicados;
- **nome duplicado**: o arquivo que já existia em Downloads é preservado e o novo vira "mesmo (1).txt".

### 1.12 Canal de blocos cru (sem base64)

Os dois lados negociam no aceite: o receptor anuncia `bulk:true` **só quando o transporte suporta**, e o
emissor usa **blocos crus** — `[tipo:1][tamanho:4][bytes]` — em vez de mensagem JSON com base64. O fim
dos blocos é um cabeçalho de tipo 2; depois dele o stream volta a ser mensagem (o `FILE_END` continua
JSON, com o hash). Quem não suporta cai no caminho antigo, sem mudança de protocolo visível.

- `IBulkTransport` + `BulkFrames` (teto de 1 MiB por bloco, cabeçalho validado **antes** de alocar);
- `ConnectSession` escreve/lê blocos com o mesmo cadeado das mensagens — nunca se misturam;
- `SecureChannel` só repassa; o par em memória dos testes implementa o mesmo contrato.

Ganho medido (transporte em memória, mesmo arquivo): **100 MB caiu de 3,0 s para 1,1 s** e 20 MB de
0,3 s para 0,1 s — o base64 custava ~33% de bytes e uma alocação de string por bloco.

### 1.13 Progresso e cancelamento no envio

A janela mostra o **percentual** durante o envio (`IProgress<long>` → rodapé) e ganhou **"Cancelar envio"**,
que cancela o `CancellationTokenSource` da tentativa: o driver manda `CANCEL`, o receptor apaga o parcial e
o histórico registra `canceled`. O botão só fica habilitado enquanto há envio em curso.

### 1.14 Falhas do emissor não deixam o receptor pendurado

Quando o emissor falha **depois do aceite** (arquivo sumiu, ficou ilegível, aceite estranho), ele antes só
desistia: o receptor continuava esperando blocos — e no modo de blocos crus esperava para sempre, porque
o `CANCEL` em JSON seria lido como cabeçalho de bloco. Agora a falha manda **fim dos blocos** (quando o
canal cru está em uso) e **depois** o `CANCEL`; o receptor sai pelos dois caminhos e apaga o parcial.

Foi encontrado por um teste novo (`A_file_deleted_after_the_offer_fails_cleanly_on_both_sides`) que apaga o
arquivo entre a oferta e o primeiro bloco. O teste fica na suíte: `Task.WaitAll` com 20 s garante que nenhum
dos dois lados "pendura".

### 1.15 Abuso do protocolo de arquivo

Testes com um par hostil mandando sequências que o fluxo normal nunca produz — e a regra é sempre a
mesma: **terminar** (nunca pendurar) e **não publicar** nada.

- `FILE_END` sem nenhum bloco → falha limpa;
- bloco com id de outra transferência → aborta;
- tipo de frame inexistente no meio → aborta com "mensagem inesperada";
- `ACCEPT` de outra transferência → o emissor recusa na hora (novo: o id do aceite passou a ser validado
  contra o id da oferta — antes era ignorado).

Os três primeiros rodam sobre um transporte **só de mensagens** (`JsonOnlyTransport`), para o teste
controlar os frames na mão sem negociar o canal de blocos no aceite.

## 2. Evidência

| Verificação | Resultado |
|---|---|
| Suíte (`SysGuard.Tests`) | **700 passaram, 0 falharam** |
| `--connect-preview --selftest` | **44/44 OK** |
| Histórico | remover um registro mantém os outros e **não apaga o arquivo**; id inexistente não altera nada |
| Janela de Transferências | smoke `rc=0` (abre e fecha sozinha) |
| Envio na janela | smoke `rc=0` com progresso e botão de cancelar |
| Retomada | 2 blocos + queda → parcial com 32 KB; segunda tentativa retoma e o arquivo final bate com a origem |
| Volume 20 MB | hash igual à origem, 0,1 s |
| Volume 100 MB | hash igual à origem, **0,3 s** pelo canal de blocos |
| Volume 512 MB | streaming (sem segurar o arquivo em memória), hash igual, 12,7 s |
| Volume 1 GB | **15,3 s**, hash igual — roda com `SYSGUARD_VOLUME_1GB=1` (é o item do gate) |
| Volume 5 GB | **118,2 s**, hash igual, ~10 GB de disco usados e liberados — roda com `SYSGUARD_VOLUME_5GB=1` |
| Falha do emissor | arquivo apagado após a oferta: os dois lados terminam em < 1 s e nada é publicado |
| Abuso | fim sem blocos, bloco de outra transferência, frame desconhecido e aceite trocado: tudo termina e nada é publicado |
| 50 arquivos | sem erro e sem sobra em staging |
| Colisão | arquivo existente preservado; novo vira " (1)" |
| Canal de blocos | 5 MB em 0,18 s com 320 blocos crus; cabeçalho inválido (tipo/tamanho) recusado antes de alocar |
| Fallback | transporte sem suporte continua no caminho de mensagens (testes de retomada e recusa) |
| PING no meio do caminho | os dois lados respondem/ignoram e a transferência conclui |
| Oferta já lida pelo agente | `ReceiveOfferedAsync` conclui com o manifesto interpretado |
| Lease do link | heartbeat para, segundo pedido é recusado, canal volta ao heartbeat depois do lease |
| Ponta a ponta | 40 KB em 3 blocos: arquivo publicado igual à origem, histórico com os dois lados `completed` |
| Recusa | oferta recusada não cria arquivo nem staging |
| Hash errado | `Failed` no receptor, `CANCEL` no emissor, **sem arquivo final** |
| Bloco fora de ordem | recusado com "bloco fora de ordem" |
| Queda no meio | canal cai → receptor `Failed`, `.part` apagado, nada publicado |
| Arquivo íntegro | conteúdo publicado em Downloads e igual ao enviado |
| Hash errado | `Failed`, **sem arquivo final**, staging vazio |
| Colisão | `nota.txt` existente → `nota (1).txt`, original intacto; terceira colisão → `a (2).bin` |
| Cancelar/no meio | `.part` apagado, nada publicado |
| Nome malicioso | `nota.txt:stream` e `..` recusados; `..\escape.txt` vira `escape.txt` **dentro** da pasta |
| Downloads | resolvido pelo shell para um diretório que existe nesta máquina |

Os 55 testes novos cobrem também: truncamento com extensão em nome de 300 caracteres, sufixo de
colisão, `IsInside` recusando `..`, oferta sem hash/válida, cabeçalho de bloco nos limites (0, 1 MiB,
1 MiB+1, índice negativo), histórico com linha corrompida e capacidade.

---

## 3. O que falta para o gate da Fase 4

O plano pede 1 B → 5 GB, 1.000 arquivos, Unicode, colisões, path traversal, hash incorreto, queda em
10/50/90% e disco cheio. Já coberto: nomes, colisão, traversal, hash, cancelamento. Falta:

1. **Canal dedicado de arquivos.** Hoje os blocos vão em base64 nas mensagens de controle (16 KiB cada,
   que cabe no teto de 64 KiB). O plano pede conexão própria para arquivo; trocar o transporte é
   localizado no `FileTransferDriver`, mas ainda não está feito.
2. **Repetir envio/cancelar** pela UI (o histórico já permite abrir arquivo/pasta e excluir registro).
3. Testes de volume (1 GB/5 GB, 1.000 arquivos, disco cheio) — precisam de tempo e espaço em disco,
   e o de disco cheio precisa de uma unidade pequena controlada.
   **cancelar** uma transferência em curso pela UI.
4. **Disco cheio**: o caminho de falha de escrita já é tratado (staging + `.part` apagado), mas o teste
   precisa de uma unidade pequena controlada; 1 GB e 5 GB já passam em streaming.

Nada disso está ligado ao bloqueador: o módulo escreve só em Downloads (ou na pasta escolhida) e no
`%LocalAppData%\SysGuard\Connect`.
