# Guardion Connect — entrega da Fase 0

**Data:** 01/12/2026 · **Base:** `4735b8b` + árvore de trabalho (Phone token sync não commitado, que
esta entrega não toca) · **SysGuard:** 1.1.3 · **Plano:** `docs/guardion-connect-plano-mestre.md` ·
**Revisão:** `docs/guardion-connect-revisao-plano-mestre.md`

Este documento registra o que a Fase 0 entregou, as decisões que o plano mandava tomar antes de
escrever código e a evidência de gate obtida. Ele não substitui o plano: as fases 1–6 continuam como
estão lá.

---

## 1. Decisões tomadas antes do código

### 1.1 Distribuição (§4.10 do plano)

**Decisão: a prévia e o agente vivem no `SysGuard.exe`, por modo (`--connect-preview`, e depois
`--connect-agent`), e o Connect só é publicado como artefato separado quando houver um instalador que
o publique.**

Motivo: `BinaryDiffersFromInstalled()` (`Program.cs:123`) transforma qualquer build nova em prompt de
atualizar/reparar com UAC e reinício dos dois serviços; publicar Connect como exe próprio agora
custaria um instalador, um atualizador e uma regra de firewall próprios antes de existir qualquer
protocolo para entregar. O custo aceito está escrito no plano e continua valendo: **enquanto o
Connect estiver no mesmo exe, ele só atualiza junto com o bloqueador.**

Consequências aplicadas nesta entrega:

- nada do Connect é publicado em `release-out/SysGuard` separadamente;
- o `build.ps1` ganhou o gate do Connect, mas continua publicando **um** artefato (o bloqueador);
- a Fase 1 não precisa de instalador novo; a partir da fase em que houver regra de firewall e
  autostart de produção, a decisão volta à mesa (é o que o §5.1/§4.10 já previa).

### 1.2 Firewall e autostart não entram na prévia

A prévia **não** cria regra de firewall, **não** eleva e **não** escreve autostart. O Windows pode
mostrar o aviso de firewall na primeira escuta; isso é comportamento esperado de uma prévia manual.
A regra inbound (perfis Private/LocalSubnet) continua nascendo no `ServiceInstaller`, que já roda
elevado, e o autostart do Connect continua sendo HKCU — nenhum dos dois foi implementado agora.

### 1.3 Preferências em HKCU, nunca em HKLM

`HKCU\Software\SysGuard\Connect` com dois valores: `PreviewEnabled` (DWORD) e `ConsentVersion`
(DWORD). Nada é escrito no `config.dat`, nos backups do bloqueador ou na chave Run HKLM da bandeja.
Ler é tolerante a falha (hive ausente, sandbox, acesso negado) e devolve o padrão **desligado**.

### 1.4 O pipe atual ganhou teto de mensagem

O plano pedia "corrigir o teto do pipe atual de brinde" (§2). Feito: `PipeServer` agora lê a
requisição com `BoundedLineReader` (4 KiB), responde `ERR TOO LONG` e fecha a conexão em vez de
crescer memória sem limite com `ReadLineAsync`. A verificação do SID do cliente continua pendente e
é pré-requisito da Fase 1 (o IPC novo do Connect).

---

## 2. O que foi entregue

### 2.1 Código

```
tools/SysGuard/Connect/
  Core/        ConnectPaths, ConnectLog, ConnectSettings, ConnectSettingsStore (registro + memória)
  Discovery/   DiscoveryAnnouncement, ConnectCapability, DiscoveryCodec, DiscoveryNet,
               DiscoveryOptions, DiscoveryService, PeerTable, SourceRateLimiter
  Diagnostics/ ConnectJson
  Ui/          DiscoveryPreviewForm
  ConnectPreview.cs        modo --connect-preview
  ConnectSelfTest.cs       checks compartilhados com o --selftest
tools/SysGuard/Core/BoundedLineReader.cs
tools/SysGuard.Tests/{ConnectDiscoveryTests,ConnectSettingsTests,BoundedLineReaderTests}.cs
```

Alterados: `Program.cs` (despacho do modo, antes dos demais para `--connect-preview --selftest` não
cair no selftest geral), `Ui/TrayApplication.cs` (item de menu), `SelfTest.cs` (checks do Connect),
`Service/PipeServer.cs` (teto), `tools/SysGuard/build.ps1`, `tools/SysGuard/README.md`.

### 2.2 Comportamento

- **Descoberta:** UDP/47653, broadcast dirigido por interface IPv4 utilizável, anúncio a cada 3 s
  com jitter de ±20%, TTL de presença 8 s, teto de 64 pares, 20 pacotes/s por origem, reenumeração de
  interfaces a cada 30 anúncios (troca de IP/NIC sem reabrir a janela).
- **Não aceita origem fora de rede privada** (RFC 1918 + link-local); loopback só com
  `--allow-loopback`/`--target` de diagnóstico. Multicast, broadcast e `0.0.0.0` são recusados.
- **Anúncio v1** (`GCPY`, 33 bytes + nome até 64 bytes): versão do protocolo, tipo, SO, flags
  reservadas, versão do app, porta de serviço (0 na prévia), identificador de instância, nome em
  UTF-8 e bitmask de capacidades. O decodificador recusa tamanho, magia, versão, tipo, flags, SO,
  nome (vazio/controle/UTF-8 inválido) e qualquer byte sobrando — sempre antes de alocar.
- **Consentimento:** a caixa da janela e o `--consent` são os dois únicos caminhos que abrem o
  socket; sem consentimento `SetPreviewEnabled(true)` devolve `false` e nada é anunciado.
- **Diagnóstico:** JSON estável (`schema: 1`) com dispositivo, preferências, interfaces, contadores e
  pares; nenhum conteúdo sensível, nenhuma chave.
- **Log:** `%LocalAppData%\SysGuard\Connect\connect.log`, rotação em 256 KiB, nunca lança.

### 2.3 O que a prévia deliberadamente não faz

Pareamento, TLS/mTLS, SAS/QR, clipboard, arquivos, input de mouse/teclado, app Android, reconexão
automática, regra de firewall, autostart, serviço/processo privilegiado. Também não há caminho de
código do Connect para `PipeClient`, `GuardEngine`, `LOCK`/`UNLOCK` ou `config.dat`.

---

## 3. Evidência de gate obtida

| Verificação | Resultado |
|---|---|
| Suíte do bloqueador (`SysGuard.Tests.exe`) | **302 passaram, 0 falharam** (eram 211; +91 do Connect) |
| `SysGuard.exe --selftest` no build Release | `rc=0`, `SELFTEST OK` em 1,4 s (inclui os 9 checks do Connect) |
| `SysGuard.exe --connect-preview --selftest` | `rc=0`, 9/9 `OK` |
| `SysGuard.exe --connect-preview --smoke-ui --seconds 2` | `rc=0` em 2,5 s (janela construída e fechada) |
| Dois processos reais se descobrindo (loopback, portas distintas) | A: enviados 4, recebidos 4, par `PC-B` (4 anúncios), eco 0, inválidos 0 · B: idem, par `PC-A` |
| Dois processos no **caminho de broadcast real** (UDP 47653, sem destino explícito) | cada um enviou 6 para `169.254.255.255` e `192.168.200.255`, recebeu 12 (6 de eco próprio filtrado + 6 do par), par identificado em `192.168.200.30:47653`, inválidos 0, recusados 0 |
| JSON de diagnóstico dos dois processos | íntegro e legível (`schema=1`, `device.name`, `device.targets`, `peers[0].capabilities = prévia`) |
| Regressão do bloqueador | nenhuma mudança de comportamento: hosts/DNS/políticas/serviços não foram tocados; 211 testes originais continuam verdes |

Comandos usados (a partir de `tools/SysGuard`):

```powershell
dotnet build ..\SysGuard.Tests\SysGuard.Tests.csproj -c Debug
..\SysGuard.Tests\bin\Debug\net10.0-windows\SysGuard.Tests.exe        # ou: dotnet run --project ..\SysGuard.Tests
$exe = "bin\Debug\net10.0-windows\SysGuard.exe"
& $exe --selftest
& $exe --connect-preview --selftest
& $exe --connect-preview --smoke-ui --seconds 2
```

Prova de dois pares em uma máquina (equivale ao "dois PCs" no que depende de código):

```powershell
& $exe --connect-preview --consent --seconds 10 --port 47801 --target 127.0.0.1:47802 --name PC-A --json $env:TEMP\a.json
& $exe --connect-preview --consent --seconds 10 --port 47802 --target 127.0.0.1:47801 --name PC-B --json $env:TEMP\b.json
# rodar os dois ao mesmo tempo: cada JSON lista o outro em peers[]
```

---

## 4. O que **não** foi verificado (e por quê)

1. **Dois PCs reais na mesma LAN.** Não há segundo computador nesta sessão. A descoberta em si já foi
   exercitada no caminho de produção (enumeração de interface → broadcast dirigido → recepção em
   `0.0.0.0:47653`, com eco próprio filtrado) por dois processos independentes nesta máquina; o que
   fica pendente é a entrega **entre máquinas** e o aviso de firewall do Windows.
   Procedimento: em cada PC, `--connect-preview --enable` e depois
   `--connect-preview --seconds 20 --json %TEMP%\connect-<pc>.json`; cada arquivo deve listar o outro
   em `peers`. Na primeira escuta, permitir `SysGuard.exe` em rede privada quando o Windows pedir.
2. **`build.ps1` completo (self-contained single-file).** Nesta sessão `nuget.org` não está
   acessível e o cache local não tem os runtime packs `10.0.15`
   (`NU1301` + `NU1100: Microsoft.NETCore.App.Runtime.win-x64 (= 10.0.15)`). O gate foi rodado com
   publicação **framework-dependent** (`dotnet publish -c Release -p:PublishSingleFile=false`), que
   exercita o mesmo código e os mesmos checks. Rodar uma vez, com internet:

   ```powershell
   pwsh -NoProfile -File .\tools\SysGuard\build.ps1
   ```

   O script agora roda, além do selftest geral: `--connect-preview --selftest` e
   `--connect-preview --smoke-ui --seconds 2`. Em máquina sem desktop interativo, `-SkipConnectChecks`.
3. **Firewall do Windows** (permitir/negar) e o comportamento em rede com AP isolation/VPN: só em
   máquina real, e é justamente o que a prévia não automatiza.
4. **App Android.** A Fase 0 não tem lado Android; as fontes em `docs/redteam/patches/` seguem sem
   alteração.

---

## 5. Riscos conhecidos e limites honestos

- **Anúncio não é identidade.** Qualquer um na LAN pode forjar nome, versão e capacidades. Por isso a
  prévia não envia conteúdo, não conecta e não tem ação de "confiar" — a confiança só nasce no
  pareamento da Fase 1.
- **Broadcast não atravessa redes diferentes.** VPN, AP isolation e firewall podem impedir a
  descoberta; o app mostra "sem destinos" em vez de fingir que encontrou.
- **A prévia não sobrevive a troca de rede com o socket já aberto para outra NIC.** A lista de
  destinos é recalculada a cada 30 anúncios (90 s); para trocar de rede na hora, feche e reabra a
  janela.
- **Windows pode pedir firewall** na primeira escuta; a prévia não eleva e não cria regra. Em
  produção isso é resolvido pelo instalador.
- **Um par com bug** é contido por limites (tamanho de datagrama, taxa por origem, teto de pares),
  não por confiança.

---

## 6. Próximos passos (Fase 1, na ordem)

1. IPC local do Connect com **nome próprio**, DACL por SID, verificação do token do cliente e prefixo
   de tamanho com teto (o `BoundedLineReader` já cobre o teto de texto; o binário precisa de prefixo).
2. Identidade por instalação: ECDSA P-256 + DPAPI CurrentUser, ID = SHA-256 do SPKI.
3. DNS-SD `_guardion-connect._tcp.local.` como descoberta de produção, com o UDP da prévia ficando
   como fallback dirigido/documentado.
4. Pareamento explícito com SAS vinculado ao transcript (ou fingerprint completo no MVP) e mTLS com
   pinning; nenhum payload antes disso.
5. Só então: input (fase 2), clipboard (fase 3), arquivos (fase 4).
