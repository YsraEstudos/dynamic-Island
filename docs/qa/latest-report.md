# Latest Report — Dynamic Island QA

Versão analisada: commit `5239323` (2026-11-12 18:09 -03) **+ WIP "controles do Pomodoro" no working tree** (15 arquivos modificados, +358/−35; novos: `PomodoroContinuity.cs`, `PomodoroNormalSessionStore.cs`, `PomodoroFreeFocusStore.cs`). Achados que citam esses arquivos refletem o WIP. Working tree do usuário não foi tocada (nenhum commit, push ou modificação fora de `docs/qa/`, `.opencode/agents/` e testes novos).
Última release publicada: 0.4.41. Data da auditoria: 2026-11-16.
Configuração: agentes V2 em `.opencode/agents/` (`qa-interface`, `qa-performance`, `qa-windows`, `qa-testes`), modelo `opencode/hy4-flash-free#high` (variante máxima disponível; "max" não existe no provedor), 18 steps, leitura permitida, edição negada, shell sob aprovação, sem subagentes aninhados. Sessões preservadas reutilizadas para todas as retransmissões.

## 1. Resumo

Quatro especialistas investigaram o repositório de forma independente (**Fase 1: 47 descobertas** + 1 nova na rodada 2 = **48**), debateram entre si (**Fase 2**, 4 confrontos obrigatórios + mini-rodada 2), o red team tentou quebrar as conclusões principais (**Fase 3**) e as classificações foram consolidadas com arbitragens por documentação oficial (**Fase 4**). **Fase 5/6 (parcial):** 2 testes criados em `tests/Island.Core.Tests/QaRound1Tests.cs` e executados de verdade — **2/2 passaram** (45 ms). Nenhuma declaração de "aprovado" sem execução; nenhuma medição inventada.

**Top findings por severidade:**
- **Crítica — UI-01**: `PomodoroTransitionWindow` é um overlay opaco de monitor inteiro, Topmost, que rouba foco/teclado por 6 s a cada transição do Pomodoro, violando o contrato "a ilha não rouba foco" (`App.xaml.cs:351-371`, `PomodoroTransitionWindow.xaml.cs:100-113`).
- **Altas confirmadas**: WIN-01 (mutex abandonado impede o app de reabrir após crash/watchdog — `OverlayWindowService.cs:89-97`); UI-03 (QUNS é global por sessão: jogo fullscreen no monitor 2 esconde a ilha em todos); WIN-03 (exclusão de captura não implementada — decisão de produto); WIN-02 (script de update mata instâncias por Path, inclusive de outros usuários/guardian).
- **Altas prováveis**: UI-02 (posicionamento na transição entre monitores de DPI misto — arbitragem: `PointToScreen` é físico, cursor/persistência OK, a transição erra); TST-01/TST-02 (TOCTOU em `Play()`/`EngageCore`); TST-04 (salto de relógio sem broadcast atrasa bloco semanal); WIN-04 (detector de fullscreen: falso negativo em jogo elevado/borderless).
- **Novo na rodada 2 — PERF-13**: `SHQueryUserNotificationState` é RPC shell síncrono despachado na thread de UI (hook OUTOFCONTEXT) — Explorer travado pode congelar a ilha por segundos. Correção convergente: remover QUNS do caminho quente resolve UI-03 + WIN-04 + PERF-13 de uma vez.
- **Triangulação (3 agentes independentes)**: watchdog de 5 s do `OnExit` pode abortar flush de persistência (TST-08 = PERF-11 = WIN-08).
- **Nota positiva**: código incomumente cuidadoso com teardown de timers/unsubscription (sem vazamento evidente); mutex `Local\` correto para Fast User Switching; amostragem oportunista correta. Soak test é cego a CPU (`TotalProcessorTime` ausente — confirmado por grep).

## 2. Reconhecimento do repositório

- C# / .NET 10 / WPF. Solução: `DynamicIsland.slnx`. Camadas: `Island.Core` (regras), `Island.Windows` (adaptadores Win32), `Island.App` (WPF).
- Testes: `tests/Island.Core.Tests`, `tests/Island.Windows.Tests`, `tools/SysGuard.Tests` (`dotnet test`; `release.ps1` exige suíte verde antes de publicar).
- **WIN-03 confirmado**: `SetWindowDisplayAffinity`/`WDA_EXCLUDEFROMCAPTURE` não existe em `src/` (zero ocorrências). README.md:89 documenta que o overlay aparece na captura — comportamento de produto, não bug; "exclusão de captura" permanece não implementada até decisão do usuário (disponível desde Windows 10 19041, mínimo do TFM — sem garantia universal em GDI/OBS/Teams/Discord).

## 3. Refutações e arbitragens (Fases 2–4)

Refutadas por confronto ou por docs oficiais: **UI-04** como bug (intenção testada em `UrgentNoticeTests.cs:54-62` p/ Paused — virou decisão de produto); **WIN-13** (docs Win32: alfa 0 deixa o mouse passar em layered window; `WS_EX_TRANSPARENT` mataria os cliques DA ilha); refinamento do WIN-01 ("construtor de Mutex lança `AbandonedMutexException`" — construtor não espera mutex existente) e alegação oposta do red team ("2 threads do mesmo processo adquirem simultaneamente" — thread affinity); **remoção do blur** e **cap de 5–6 geradores** do qa-performance (retiradas por consenso); alegação de que `if(changed)` mitiga o custo do metering (a própria interface retirou — `SequenceEqual` quase nunca é igual com áudio ativo). Arbitragens por docs Microsoft: `PointToScreen` devolve pixels físicos; quem trata `AbandonedMutexException` passa a possuir o mutex; hit-test de layered window por alfa.

## 4. Testes (Fases 5–6)

| Teste | Arquivo | Estado |
|---|---|---|
| `Play_then_immediate_pause_still_pauses_and_keeps_the_plan_progress` (discriminador TST-01: atomicidade ≠ debounce) | `tests/Island.Core.Tests/QaRound1Tests.cs` | **EXECUTADO: PASSOU** (2/2, 45 ms) |
| `Wall_clock_jump_forward_and_backwards_does_not_change_remaining` | `tests/Island.Core.Tests/QaRound1Tests.cs` | **EXECUTADO: PASSOU** (2/2, 45 ms) |
| TST-01 concorrente (`Rapid_double_Play_does_not_restart_a_fresh_plan`) e TST-02 (`Concurrent_engage_does_not_reset_the_first_locked_plan`) | — | **BLOQUEADO**: exigem seams de teste em produção (`PlayDecisionProbe`/`EngageDecisionProbe`, 2 propriedades internas + 1 linha de invocação cada) — rascunhos prontos, aguardando aprovação |
| Demais 12 testes propostos (mutex, DPI, transição, QUNS offload, soak CPU, angry writer) | ver `test-matrix.md` | PROPOSTO (projetados pelo red team com testes discriminadores) |

## 5. Correções de produção propostas (NENHUMA aplicada — usuário decidiu: auditoria sem mudanças de código, 2026-11-16)

1. **WIN-01**: `TryAcquire` com `new Mutex(false, name, out createdNew)` + `WaitOne(0)`, tratando `AbandonedMutexException` como aquisição válida (direção validada por docs .NET; verificar `ReleaseMutex` em `SingleInstanceGuard.cs:105`).
2. **UI-03+WIN-04+PERF-13**: remover `SHQueryUserNotificationState` do caminho quente do `FullscreenDetector` (QUNS vira hint, geometria por monitor decide) — e reavaliar fullscreen em `WM_DISPLAYCHANGE`/DPI change (WIN-05, patch pequeno).
3. **UI-04 (decisão de produto)**: urgentes enfileirados para exibição pós-fullscreen, ou descarte mantido.
4. **UI-01 (após redesenho do red team)**: transição não-ativante (`ShowActivated=False`) preservando dismiss por teclado; medir antes de mexer no timer de 50 ms.

## 6. Divergências abertas

- **WIN-04 span mode**: qa-interface contesta mexer na geometria de `CoversMonitor` (defeito real: `FullscreenChanged(bool)` sem índice de monitor); qa-windows mantém falso positivo em span. Exige evidência em Windows real.
- A/B de renderização (4 células: blur on/off × SoftwareOnly/Default) desenhado e acordado — executar ou registrar como proposta.

## 7. Encerramento

Decisões do usuário (2026-11-16): **auditoria apenas** — nenhuma mudança em código de produção (seams recusados, fixes não autorizados, UI-04 mantida como está); A/B de renderização registrado como proposta. A auditoria está encerrada: TST-01/TST-02 permanecem PROVÁVEIS, com rascunhos de teste e fix preservados; as correções propostas (WIN-01, QUNS, WIN-05, UI-01) ficam documentadas neste relatório e no board para execução futura, se desejado.

Arquivos criados/escritos: `.opencode/agents/*.md` (configuração dos 4 agentes), `docs/qa/*` (artefatos da auditoria) e `tests/Island.Core.Tests/QaRound1Tests.cs` (novo, aditivo, 2/2 passando — **nenhum arquivo em `src/` foi alterado**).
