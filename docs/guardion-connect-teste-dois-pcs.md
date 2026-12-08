# Guardion Connect — roteiro de teste em dois PCs

**Para:** gate das Fases 1, 2, 3 e 4 · **Atualizado:** 01/12/2026

O software está coberto por 688 testes e 44 checks de selftest, mas **três coisas só se provam em duas
máquinas**: TLS de verdade entre keystores diferentes, input atravessando a rede e clipboard/arquivos com
latência real. Este roteiro é o que rodar quando houver dois PCs.

Requisitos: os dois PCs na **mesma rede local** (não use Wi-Fi público), Windows 10/11, SysGuard igual nos
dois, um teclado e um mouse.

---

## 0. Antes de começar (nos dois PCs)

1. `SysGuard.exe --connect-doctor` — o relatório tem que terminar sem `FALHA`.
   - `identidade` precisa estar `OK` (não `AVISO` de keystore indisponível);
   - portas TCP 47654 e UDP 47653 livres;
   - anote o **ID** de cada máquina (`--connect-doctor` mostra os 16 primeiros caracteres).
2. Abra a janela de Dispositivos nos dois e ligue a descoberta.
3. Confirme que cada um **vê o outro** na lista "Na mesma rede". Se não vir: firewall do Windows
   (permitir SysGuard em redes privadas) e confirme que os dois estão na mesma sub-rede.

## 1. Pareamento (Fase 1)

| Passo | O que fazer | O que deve acontecer |
|---|---|---|
| 1.1 | PC A: selecionar B → **Parear**; PC B: **Abrir janela de pareamento** | As duas janelas mostram o **mesmo código de 6 dígitos** |
| 1.2 | Conferir o código e confirmar nos dois | Cada lado mostra o outro em "Pares com pin", com impressão digital igual |
| 1.3 | Repetir com um código diferente (recusar) | Nada é pinado; o log registra a recusa |
| 1.4 | Fechar e reabrir o app; parear de novo | Reconecta **sem** pedir código (pin persistido) |

Registre: hora, IDs, e se o código coincidiu na primeira tentativa.

## 2. Controle remoto (Fase 2)

| Passo | O que fazer | O que deve acontecer |
|---|---|---|
| 2.1 | PC B: **Aceitar controle remoto** ligado; A: **Autorizações...** → controle remoto ligado | — |
| 2.2 | PC A: **Conectar (heartbeat)** e depois **Controlar o outro PC** | Confirmação; após aceitar, cruzar a borda direita leva o mouse para B |
| 2.3 | Mover o mouse, clicar, digitar, rolar | B reage como se fosse local; A **não** move o cursor enquanto controla |
| 2.4 | **Ctrl+Alt+Pause** em A | Controle volta na hora; nada fica pressionado em B |
| 2.5 | Repetir 2.2 e derrubar o link (desligar Wi-Fi de A) | B solta tudo em ≤ 6 s e o cursor de A volta ao normal |
| 2.6 | Repetir 2.2 e fechar a janela de A | O controle termina e B solta tudo |

**Crítico:** em nenhum caso uma tecla pode ficar presa em B. Se acontecer, pare o teste e guarde o log dos
dois lados (`%LocalAppData%\SysGuard\Connect\connect.log`).

## 3. Clipboard (Fase 3 e 6)

| Passo | O que fazer | O que deve acontecer |
|---|---|---|
| 3.1 | Nos dois: **Clipboard do Connect** ligado; **Autorizações...** → clipboard ligado | — |
| 3.2 | Copiar um texto em A, colar em B | Texto chega em ≤ 2 s, uma vez só (sem eco) |
| 3.3 | Copiar em B, colar em A | Volta igual |
| 3.4 | Copiar de um gerenciador de senhas (KeePass/1Password) | **Nada** é transmitido; o log registra "conteúdo marcado como privado" |
| 3.5 | Desligar o clipboard em A e copiar | Nada sai |
| 3.6 | Copiar uma imagem (print de tela) em A, colar em B | Imagem chega; acima de 2 MiB vai por oferta e demora um pouco mais |
| 3.7 | Copiar texto formatado de um navegador | B cola com formatação (HTML) |

## 4. Arquivos (Fase 4)

| Passo | O que fazer | O que deve acontecer |
|---|---|---|
| 4.1 | Nos dois: **Receber arquivos** ligado; **Autorizações...** → arquivos | — |
| 4.2 | A → B: enviar um arquivo de 10 MB | B recebe em Downloads, hash conferido, histórico com "concluído" |
| 4.3 | Repetir o mesmo nome | B publica como "nome (1).ext" e preserva o antigo |
| 4.4 | Enviar 100 MB e **cancelar** no meio | B não publica nada e o parcial é apagado |
| 4.5 | Enviar 1 GB e derrubar o Wi-Fi no meio; religar | A reoferece, B retoma do parcial e o arquivo final bate byte a byte |
| 4.6 | Enviar um arquivo com nome `CON.txt` e outro com `a<b>.txt` | Nomes saneados, nada falha |

## 5. O que registrar (para fechar os gates)

- versão do SysGuard e hash do commit nos dois PCs;
- resolução e DPI de cada um (100/125/150/200%);
- latência percebida do input e do clipboard;
- resultado de cada linha das tabelas (passou/falhou + observação);
- logs dos dois lados quando algo falhar;
- qualquer tecla presa: qual, em que passo, e se soltou sozinha.

Com isso, os gates das Fases 1–4 passam de "provado em software" para "provado em hardware".
