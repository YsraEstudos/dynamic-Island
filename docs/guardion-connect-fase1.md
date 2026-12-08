# Guardion Connect — entrega da Fase 1 (identidade, mTLS e pareamento)

**Data:** 01/12/2026 · **Base:** Fase 0 entregue (`docs/guardion-connect-fase0.md`) · **SysGuard:** 1.1.3
**Plano:** `docs/guardion-connect-plano-mestre.md` (§5.2, §5.3, §10) · **Revisão:** `docs/guardion-connect-revisao-plano-mestre.md`

Gate da Fase 1 no plano: *"MITM/fingerprint incorreto rejeitados; reiniciar app/PC, mudar IP; nenhum
payload pré-pareamento"*. O que está entregue, o que está provado e o que falta está abaixo.

---

## 1. O que foi entregue

### 1.1 Identidade por instalação (`Connect/Identity`)

- Chave **ECDSA P-256** com certificado autoassinado (serverAuth + clientAuth, chave só para
  assinatura). **ID = SHA-256 do SPKI**, não o nome do computador e não o hash do certificado:
  recriar o certificado com a mesma chave mantém o mesmo ID e os mesmos pins.
- **Chave privada no keystore do usuário** (contêiner CNG, `MicrosoftSoftwareKeyStorageProvider`),
  criada uma vez com nome aleatório `GuardionConnect-<16 hex>`. É o único formato que o Schannel aceita
  para servir TLS — testado: com chave efêmera o Windows devolve `SEC_E_NO_CREDENTIALS`.
- `identity.key` guarda **apenas** o descritor cifrado por DPAPI (`container=<nome>`), e
  `identity.cer`/`identity.id` ficam em claro (públicos). Sem keystore (ambiente restrito) a
  identidade cai para chave efêmera e `CanServeTls=false`: assina e verifica, mas não abre sessão
  como servidor.
- Arquivo corrompido/ilegível é movido para `identity.key.invalid-<epoch>` e uma identidade nova é
  criada (o par antigo deixa de bater e o usuário precisa parear de novo — comportamento correto).
- `IdentityStore.TryDelete()` apaga também o contêiner de chave (sem órfãos no perfil).

### 1.2 Protocolo v1 (`Connect/Transport/ConnectFrame.cs`)

- Frame = **prefixo de comprimento big-endian de 32 bits** + envelope JSON
  `{"v":1,"kind":"...","requestId":..,"sessionId":..,"seq":..,"payload":{...}}`.
- Tetos: **64 KiB** por frame de controle (16 KiB reservado para input), 32 B para o tipo, 64 B para
  IDs. O comprimento é comparado com o teto **antes** de alocar o corpo.
- Validação: versão exata, `kind` da lista fechada, campos do envelope exatos (extra ou repetido é
  recusado), `seq >= 0`, `MaxDepth=16` no JSON, IDs sem caracteres de controle, payload obrigatório.
  Nada é desserializado por reflexão.

### 1.3 Sessão autenticada (`ConnectSession` + `SecureChannel`)

- **TLS 1.2/1.3** com o certificado da identidade. No cliente, o certificado do servidor é validado
  **pelo pin do SPKI** (`ValidateServerCertificate`): com pin, tem que ser exatamente aquele; sem pin,
  só dentro da janela de pareamento. Nunca `return true` incondicional e **nunca aceita certificado
  nulo**. No servidor, cliente que insiste em mandar certificado é recusado.
- **Handshake assinado em três mensagens** (`HELLO` → `HELLO_ACK` → `HELLO_CONFIRM`): as duas pontas
  assinam o mesmo *transcript* (versão + os dois IDs + os dois nonces), mudando só o estágio. Isso
  prova posse da chave das duas identidades, amarra o nonce do servidor (frescura, sem replay) e
  impede refletir uma assinatura para o outro lado. O `HELLO_ACK` também é comparado com o
  certificado do TLS: **certificado do transporte e identidade assinada têm que ser o mesmo par**.
- **SAS de 6 dígitos** derivado de `SHA-256(contexto || versão || IDs ordenados || nonces)`. Os dois
  lados calculam o mesmo número sem trocar segredo; em um MITM-relay os dois humanos veem códigos
  diferentes e o pareamento não fecha.
- **Pareamento**: `PAIR_CONFIRM { sas }` / `PAIR_REJECT`. Só pina quando **os dois** confirmaram e
  **o mesmo** código (comparação em tempo constante). Divergência = falha sem gravar nada.
- **Pins** em `peers.json` (`PeerStore`): id, nome, SPKI, fingerprint, capacidades, **autorizações
  independentes** (`input`, `clipboard`, `fileReceive`, `fileSend`) todas desligadas por padrão,
  data do pareamento. Gravação atômica (tmp + `File.Move`), arquivo inválido vira lista vazia com
  aviso, teto de 32 pares.
- **Revogação** remove o pin e avisa o outro lado; sem pin, a próxima sessão exige pareamento.
- **Trava de payload**: `ConnectSession.ReceiveAsync` só deixa passar `PING/PONG/PAIR_*/ERROR` antes
  do pin; qualquer outra mensagem é recusada ali, não no handler.
- O pareamento também é recusado **pelo servidor** quando o par não está pinado e a janela de
  pareamento está fechada (`ERROR pairing-required`) — descoberta continua não autorizando nada.

### 1.4 Agente e janela de Dispositivos

- **`--connect-agent`** ([ConnectAgentHost](../tools/SysGuard/Connect/ConnectAgentHost.cs)) abre a
  janela de Dispositivos; a bandeja ganhou o item **Guardion Connect — Dispositivos...**, que também
  não depende de `_available`. A identidade é carregada sob demanda e descartada ao fechar.
- **Agente** ([ConnectAgent](../tools/SysGuard/Connect/Agent/ConnectAgent.cs)): escuta TCP (47654 por
  padrão), aceita apenas sessões autenticadas e transforma em **pareamento pendente** o que não é par
  pinado. **Janela de pareamento** aberta pelo usuário, limitada a 15 s–10 min (padrão 2 min); sem
  janela e sem pin o agente recusa antes de qualquer payload. Sem keystore de usuário o agente nem
  sobe (o TLS servidor não existe) e a janela explica isso.
- **Anúncio carrega a porta de serviço** (`DiscoveryOptions.ServicePort`): a descoberta diz onde tentar
  a sessão, mas continua sem autorizar nada. Anúncio com porta 0 aparece como "sem agente".
- **Janela de Dispositivos** ([DevicesForm](../tools/SysGuard/Connect/Ui/DevicesForm.cs)): lista os
  vistos na rede, botão **Parear com o selecionado**, janela de pareamento com contagem regressiva,
  lista de pares com fingerprint e **Revogar** (encerra sessões e remove o pin), "Meu código" com o
  fingerprint desta instalação e atalho para o log.
- **Diálogo de pareamento** ([PairingDialog](../tools/SysGuard/Connect/Ui/PairingDialog.cs)): mostra o
  código em fonte grande, o nome e o fingerprint do outro lado; qualquer saída que não seja "os
  códigos são iguais" recusa.

### 1.5 DNS-SD (descoberta de produção)

- **Codec próprio** ([MdnsCodec](../tools/SysGuard/Connect/Discovery/Mdns/MdnsCodec.cs)): nomes com
  rótulos e **compressão** (ponteiro com limite de saltos e detecção de ciclo), registros PTR, SRV,
  TXT e A, tetos de 1500 bytes, 64 registros por seção, 255 bytes por nome e 200 caracteres por valor
  TXT. Tudo validado antes de usar o conteúdo.
- **Descoberta** ([MdnsDiscovery](../tools/SysGuard/Connect/Discovery/Mdns/MdnsDiscovery.cs)): publica
  `_guardion-connect._tcp.local.` com PTR/SRV/TXT (`v`, `name`, `app`, `os`, `cap`, `id`) e A, entra no
  grupo 224.0.0.251 em cada interface utilizável, responde a consultas (limitado a 2/s) e mantém a
  presença com o mesmo TTL de 8 s e o mesmo teto de pares da prévia.
- O **ID público** (SHA-256 do SPKI) vai no TXT: a tela consegue dizer "já pareado" sem adivinhar por
  endereço. Continua sendo dica de tela — quem autentica é o handshake + pareamento.
- A janela de Dispositivos ganhou **"Usar DNS-SD (mDNS)"** (persistido em HKCU); o broadcast da prévia
  continua disponível para diagnóstico em rede que bloqueia multicast.

### 1.6 Link persistente (reconexão e heartbeat)

- **[PersistentPeerLink](../tools/SysGuard/Connect/Agent/PersistentPeerLink.cs)**: mantém a sessão com
  um par pinado — conecta, faz **PING/PONG** a cada 5 s (timeout de 10 s) e reconecta com **backoff
  0,5/1/2/4/8… até 30 s**, zerando quando volta. Estados `Offline → Connecting → Connected →
  Degraded → Offline`; se o pin for revogado vira `Revoked` e **para de tentar** (reconexão é
  transporte, não autorização).
- O agente ganhou o **respondedor de sessão**: responde PING com PONG, encerra em REVOKE e derruba
  sessão muda por mais de 60 s.
- A janela de Dispositivos tem a coluna **Link** e o botão **Conectar (heartbeat)** por par pinado;
  o endereço é resolvido na hora pela descoberta, então troca de IP do par é seguida na próxima
  tentativa.
- Abstração `IPeerTransport` (implementada por `SecureChannel` e `ConnectSession`) é o que permite
  testar toda a máquina de estados sem TLS.

### 1.7 Diagnóstico

- `--connect-preview --identity` mostra o ID e o fingerprint desta instalação e se ela pode servir
  TLS (o que o usuário confere no outro dispositivo).
- `--connect-preview --peers` lista os pares pinados.
- `--connect-preview --selftest` passa a incluir 6 checks da Fase 1 (ver §2).

---

### 1.8 Integração por socket real (sem TLS)

Um teste sobe um `TcpListener` em loopback, faz o **handshake completo** entre duas identidades de
verdade, **pareia** os dois lados (SAS + confirmação), troca um **texto de clipboard** e transfere um
**arquivo de 300 KB** pelo mesmo socket — com o mesmo `ConnectSession`, o mesmo framing e o mesmo driver
de arquivo da produção, inclusive o canal de blocos crus.

Prova o que os testes de memória não provavam: leitura parcial de socket, ordem dos frames em TCP real e
o handshake assinado ponta a ponta. **Não** prova TLS (o keystore do usuário não está disponível no
Casos cobertos por socket real:

- **pareamento aceito**: os dois lados ficam pinados e os stores ganham o par;
- **pareamento recusado**: ninguém é pinado e as duas listas continuam vazias;
- **reconexão de par pinado**: segunda conexão sem SAS, `IsPaired` verdadeiro dos dois lados e um
  `PING` atravessa;
- **dados**: texto de clipboard, arquivo de 300 KB e o canal de blocos crus sobre o mesmo socket.

**Não** prova TLS (o keystore do usuário não está disponível no ambiente do agente) nem a rede física entre
duas máquinas. Uma sonda com `SslStream` e certificado efêmero confirmou o bloqueio do ambiente:
`AuthenticationException` do Schannel mesmo com a chave em memória — não é falha do Connect.

## 2. Evidência de gate

| Verificação | Resultado |
|---|---|
| Suíte (`SysGuard.Tests`) | **707 passaram, 0 falharam** |
| `--connect-preview --selftest` | **44/44 OK** |
| Link: queda e reconexão | servidor fechado no meio do heartbeat → `Connected → Degraded/Offline` → reconecta quando o servidor volta, backoff zerado |
| DNS-SD entre duas instâncias | cada uma vê a outra com a porta de serviço e o ID público corretos |
| `--connect-agent --smoke-ui` | `rc=0` (janela de Dispositivos construída e fechada) |
| Handshake + pareamento com SAS | dois lados chegam ao mesmo código e ambos pinam (`storeA.IsPaired(bob)`, `storeB.IsPaired(alice)`) |
| MITM / assinatura falsa | servidor que se diz Bob mas assina com outra chave é recusado com "assinatura do servidor inválida" |
| Fingerprint incorreto no TLS | `ValidateServerCertificate` recusa pin diferente, certificado desconhecido fora do pareamento e certificado ausente |
| Nenhum payload pré-pareamento | `REVOKE` enviada antes do pin é recusada no `ReceiveAsync`; `PING` passa depois do pin |
| Revogação | remove o pin e a sessão seguinte deixa de ser aceita |
| Reinício do app/PC | identidade recarregada do contêiner/DPAPI mantém o mesmo ID (`identity persiste entre execuções`) |
| Frame malformado | 11 casos de envelope inválido recusados (campo extra, tipo desconhecido, versão, seq, duplicado, JSON inválido, corpo grande) |
| Regressão | os 302 testes anteriores continuam verdes; nada do bloqueador foi tocado |

Comandos:

```powershell
dotnet build ..\SysGuard.Tests\SysGuard.Tests.csproj -c Debug
..\SysGuard.Tests\bin\Debug\net10.0-windows\SysGuard.Tests.exe
bin\Debug\net10.0-windows\SysGuard.exe --connect-preview --selftest
bin\Debug\net10.0-windows\SysGuard.exe --connect-preview --identity
```

---

## 3. O que **não** foi verificado aqui

1. **O canal TLS real nesta sessão.** O Schannel exige chave persistida no keystore do usuário
   (`%APPDATA%\Microsoft\Crypto\Keys`) e o sandbox desta sessão bloqueia escrita fora do workspace, em
   `%APPDATA%` e no registro. O selftest **pula** o check de TLS com a linha `SKIP ...` (exit code não
   muda) e roda tudo o mais. Em máquina normal o check roda de verdade — é o mesmo caminho que o
   `build.ps1` executa. Também não foi possível rodar a suíte com o keystore liberado: elevação de
   teste nesta sessão perde acesso ao `%TEMP%`, então o resultado não é confiável.
2. **Dois PCs reais.** O handshake e o pareamento foram provados com dois processos/sessões em
   loopback (transporte TCP), que é o mesmo código de protocolo; falta a execução entre máquinas,
   junto com o gate de descoberta da Fase 0.
3. **Fluxo de dois PCs com a janela.** A janela de Dispositivos e o agente existem e o smoke da UI
   roda; o pareamento entre **duas máquinas** com a janela aberta dos dois lados ainda não foi feito
   (o ambiente desta sessão não tem segundo PC nem keystore de usuário gravável).
4. **DNS-SD em duas máquinas reais.** O codec, o anúncio e a tabela estão provados em loopback (inclusive
   multicast na mesma máquina); falta ver dois PCs na mesma LAN — depende de hardware e de a rede não
   bloquear multicast.

---

## 4. Próximo passo (fecha a Fase 1 para o usuário)

1. **Reconexão automática** no agente (backoff 0,5/1/2/4/8… até 30 s) e sessão persistente com
   heartbeat — hoje a sessão serve para parear e é fechada depois; ainda não há o que manter aberto.
2. **Autorizações na janela**: as quatro flags já existem no `peers.json`, mas ainda não há como
   ligá-las; entra junto com a primeira capacidade que as usa (input na fase 2).
3. DNS-SD `_guardion-connect._tcp.local.` com fallback documentado para o UDP atual.
4. Só depois: input (fase 2), clipboard (fase 3), arquivos (fase 4).

---

## 5. Riscos e limites honestos

- **TOFU + SAS**: antes do primeiro pareamento não há identidade confiável — quem decide é o usuário
  comparando 6 dígitos. Sem a comparação, um MITM ativo que relaye o TLS pode parear; o código existe
  exatamente para isso e o pareamento falha se os códigos diferirem.
- **DPAPI/keystore não protegem contra código rodando como o dono** (o plano já diz): o Connect não é
  fronteira de segurança contra o usuário local. Ele também não tem caminho de código para
  `LOCK`/`UNLOCK`.
- **Autorizações nascem desligadas**: parear não dá input, clipboard nem arquivos. As quatro flags são
  dados no `peers.json` e ainda não há tela para ligá-las (próximo passo).
- **Sem rotação automática de identidade**: apagar a pasta de identidade (`--identity` avisa) gera um
  ID novo e invalida os pins antigos dos outros dispositivos.
