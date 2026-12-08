# Guardion Connect — estado atual

**Atualizado:** 01/12/2026 · **Plano:** [guardion-connect-plano-mestre.md](guardion-connect-plano-mestre.md)

Uma página para responder "o que já existe, o que está provado e o que falta". Cada fase tem o
documento de entrega com a tabela de evidências completa.

---

## 1. Fases

| Fase | Entrega | Evidência | Falta |
|---|---|---|---|
| **0** | modo `--connect-preview`, flag, consentimento, log próprio, descoberta não autenticada, diagnóstico | `docs/guardion-connect-fase0.md` | — |
| **1** | identidade ECDSA P-256 (ID = SHA-256 do SPKI), TLS 1.2/1.3 com pin, handshake assinado, SAS de 6 dígitos, `peers.json`, revogação, DNS-SD próprio | `docs/guardion-connect-fase1.md` | gate em **dois PCs** |
| **2** | sessão de input (ENTER→ACK, epoch/sequência), ganchos `WH_MOUSE_LL`/`WH_KEYBOARD_LL`, `SendInput`, coordenador (borda, delta, escape), recepção no agente, maratona de 300 sessões | `docs/guardion-connect-fase2.md` | gate em **dois PCs** |
| **3** | clipboard de texto: protocolo, filtro de privacidade, watcher (só leitura), ponte, eco/ordem/cópia local, autorização por par | `docs/guardion-connect-fase3.md` | gate em **dois PCs** |
| **4** | arquivos: nome saneado, staging + commit atômico, hash, histórico, retomada, reoferta automática, **canal de blocos**, progresso/cancelar, 100 MB | `docs/guardion-connect-fase4.md` | 1 GB/5 GB, disco cheio |
| **5** | autostart em HKCU, limpeza de staging, pausa em tela cheia, indicador de pausa | `docs/guardion-connect-fase5.md` | menu do Explorer |
| **6** | clipboard rico: imagem (PNG), imagem grande por oferta + blocos (até 32 MiB), HTML/RTF | `docs/guardion-connect-fase6.md` | Android |

## 2. Números

| Item | Valor |
|---|---|
| Testes | **707 verdes, 0 falhas** (inclui integração por socket real; volume de 1 GB e 5 GB com `SYSGUARD_VOLUME_1GB=1` / `SYSGUARD_VOLUME_5GB=1`) |
| Selftest do Connect | **44 checks** (`--connect-preview --selftest`) |
| Selftest geral | `--selftest` verde |
| Janelas com smoke | Dispositivos, Transferências, prévia de descoberta |
| Código do módulo | 70 arquivos, ~16 mil linhas em `tools/SysGuard/Connect` |
| Fuzz | ~600 entradas hostis × ~20 parsers, nenhuma exceção |

## 3. O que só pode ser provado fora daqui

| Item | Por quê |
|---|---|
| Dois PCs (input e clipboard) | precisa de hardware, latência real e dois teclados |
| Disco cheio | 1 GB (15,3 s) e 5 GB (118 s) já passam em streaming; falta a unidade pequena controlada |
| Menu de contexto do Explorer | precisa gravar `HKCU\Software\Classes` (bloqueado no ambiente do agente) |
| Android | é outro app (não existe no repositório) |
| TLS servidor | depende do keystore do usuário; no ambiente do agente o Schannel recusa (`SEC_E_NO_CREDENTIALS`) |

## 4. Como verificar em qualquer máquina

```powershell
# suíte inteira
dotnet run --project tools/SysGuard.Tests

# selftest do Connect (não abre janela)
SysGuard.exe --connect-preview --selftest

# diagnóstico de rede/identidade/pares (grava relatório em %TEMP% e abre)
SysGuard.exe --connect-doctor

# publicação + todos os gates
pwsh tools/SysGuard/build.ps1
```

## 5. Riscos conhecidos

- **Input** é a parte mais perigosa: sempre com confirmação, escape fixo (Ctrl+Alt+Pause) e
  `RELEASE_ALL` em toda saída. A maratona de 300 sessões cobre o software; o hardware ainda não.
- **Clipboard** nunca transmite o que tem marcador de exclusão/segredo, e o watcher só lê.
- **Arquivos** só publicam depois do hash; parcial só sobrevive a queda de transporte.
- **Serviço** (fora do Connect): a instalação agora copia as dependências e reescreve o `hosts` no lugar
  quando o rename é negado — os dois defeitos que apareceram na máquina do usuário.
