# QA Board — Dynamic Island

Estado analisado: commit `5239323` (2026-11-12), working tree com ~26 arquivos pendentes.
Equipe: qa-interface, qa-performance, qa-windows, qa-testes (modelo `opencode/hy4-flash-free#high` — variante máxima de pensamento disponível; "max" não existe no provedor).
Rodada atual: FASE 1 — investigação independente em andamento.

## Descobertas (IDs estáveis)

| ID | Título | Severidade | Estado | Agente |
|----|--------|-----------|--------|--------|
| TST-01 | `Play()` TOCTOU: duplo clique reinicia plano em vez de pausar (PomodoroTimer.cs:351-364) | alta | PROPOSTA — fix NÃO AUTORIZADO (usuário decidiu auditoria sem mudanças de código, 2026-11-16); discriminador sequencial EXECUTADO e PASSOU (QaRound1Tests) e teste concorrente desenhado com rascunho pronto | qa-testes |
| TST-02 | `AngryPomodoro.EngageCore` duplo acionamento: checagem de sessão fora do lock (AngryPomodoro.cs:105-156) | alta | PROPOSTA — teste BLOQUEADO (exige seam; usuário decidiu auditoria sem mudanças de código, 2026-11-16) | qa-testes |
| TST-03 | `Toggle()` mesma janela TOCTOU de Play (PomodoroTimer.cs:339-345) | média | PROPOSTA | qa-testes |
| TST-04 | Weekly schedule arma one-shot sem rechecagem (PomodoroWeeklySchedule.cs:368-402) | alta | PROVÁVEL (escopo reduzido na Fase 2: WM_TIMECHANGE normal já tratado em App.xaml.cs:763; cenário real = snapshot de VM/suspensão SEM broadcast) | qa-testes (contestação parcial qa-windows) |
| TST-05 | Save de sessão normal lê+desserializa arquivo a cada tick de 5 s com Flush(true) no dispatcher (PomodoroNormalSessionStore.cs:23, PomodoroContinuity.cs:28,64) | média | PROPOSTA | qa-testes |
| TST-06 | Restore de sessão normal ignora ControlsLocked deixado por Angry (ordem de restauração no startup) | média | PROPOSTA | qa-testes |
| TST-07 | AngryLiveStateStore descarta FreeFocusId/FreeFocusProfileId na serialização | média | PROPOSTA | qa-testes |
| TST-08 | Watchdog de exit (5 s) roda antes dos Dispose de persistência — snapshot desatualizado | baixa | PROPOSTA | qa-testes |
| TST-09 | NextOccurrence em transição DST aceita instante inexistente localmente (PomodoroSchedule.cs:212-217) | média | PROPOSTA | qa-testes |
| TST-10 | AdjustMinutes altera PhaseDuration mas _planFocusDuration capturado não acompanha (PomodoroTimer.cs:469-484) | média | PROPOSTA | qa-testes |
| UI-01 | PomodoroTransitionWindow: overlay opaco de monitor inteiro, Topmost, rouba foco/teclado por 6 s em cada transição (PomodoroTransitionWindow.xaml.cs:100-113, App.xaml.cs:351-371) | crítica | PROPOSTA | qa-interface |
| UI-02 | Posicionamento multi-monitor: WPF Left/Top são DIPs da JANELA; dividir físico pela escala do monitor DESTINO erra na transição entre monitores (IslandWindow.xaml.cs:571-576) | alta | PROVÁVEL (bug parcial — arbitragem docs WPF/dotnet#3105: PointToScreen=physical OK, transição erra; requer runtime) | qa-interface + qa-windows |
| UI-03 | QUNS_RUNNING_D3D_FULL_SCREEN é sistêmico: jogo fullscreen no monitor 2 esconde a ilha em todos (FullscreenDetector.cs:177-180, WindowInspection.cs:27-30) | alta | CONFIRMADA estática (QUNS global por sessão — confirmado qa-windows; convergência 2 agentes; fix: QUNS como hint + geometria por monitor) | qa-interface + qa-windows |
| UI-04 | Notícia Urgent é descartada durante suspensão (IslandStateReducer.cs:116-120) | alta | REFUTADA como bug (intenção testada: UrgentNoticeTests.cs:54-62 para Paused) — DECIDIDO PELO USUÁRIO (2026-11-16): manter comportamento atual (descarte) | qa-interface (contestada por qa-windows e qa-testes) |
| UI-05 | docs/design-system.md vazio (1 linha); nenhum Acrylic/Mica real no código (WindowAppearance.cs:24-25) | média | PROPOSTA | qa-interface |
| UI-06 | Tema claro ignorado: dark title bar forçado incondicional, paleta hardcoded (WindowAppearance.cs:8-19) | média | PROVÁVEL (DWM APLICA dark mesmo em tema claro — arbitragem qa-windows; decisão de produto, não bug; fallback 19 = dead code em TFM 19041+) | qa-interface + qa-windows |
| UI-07 | README diz "relógio do sistema"; timer usa TickCount64 monotônico e forecast usa DateTime.Now (PomodoroTimer.cs:88-93, PomodoroWidget.xaml.cs:324) | média | PROPOSTA | qa-interface |
| UI-08 | BlurEffect de transição rasterizado em software e escala com DPI² (IslandTransitions.cs:43-46,375-379) | média | PROPOSTA | qa-interface |
| UI-09 | SessionResume sem lock não dispara Nudge/RefreshSurface — janela layered pode ficar branca (App.xaml.cs:742-761, IslandWindow.xaml.cs:207-242) | média | PROPOSTA | qa-interface |
| UI-10 | TimeChanged não atualiza forecast do widget Pomodoro (App.xaml.cs:763-764, PomodoroWidget.xaml.cs:309,324) | média | PROPOSTA | qa-interface |
| UI-11 | UiSignal/DispatcherTimer do PomodoroWidget não descartados no Unloaded (PomodoroWidget.xaml.cs:100,116-127) | baixa | PROPOSTA | qa-interface |
| UI-12 | SessionNameText é código morto; objetivo da sessão só em tooltip inacessível por teclado (PomodoroWidget.xaml.cs:247-251) | baixa | PROPOSTA | qa-interface |
| PERF-01 | Abertura WASAPI bloqueia a UI no Play de Sons de foco (FocusAudioOutput.cs:44-48, Call:158) | média | PROPOSTA — fix redesenhado pelo red team: timeout não elimina hitch; estado "iniciando" explícito; risco de playback zumbi pós-Stop; teste discriminador proposto | qa-performance + qa-testes |
| PERF-02 | WinEvent hook EVENT_OBJECT_NAMECHANGE global (idProcess=0) entregue na thread de UI durante sessão Angry (ForegroundSiteGuard.cs:155-166) | média | PROPOSTA | qa-performance |
| PERF-03 | Metering do mixer publica snapshot completo a 25 Hz com array realocado por tick + CurrentId() por refresh (AudioMixerThread.cs:14, MixerWidget.cs:102-149) | média | PROPOSTA — consenso Fase 2 + rodada 2: 20 Hz + dedupe por epsilon; incrementos REJEITADOS; SequenceEqual quase NUNCA igual com áudio ativo (Peak mutável por tick) → if(changed) quase nunca suprime; otimização interna ao service (delta de Peak), contrato preservado | qa-performance + qa-interface |
| PERF-04 | Síntese de áudio contínua sample-a-sample em Sons de foco (FocusMixWaveProvider.cs:18-36) | média | CAP DE 5–6 GERADORES RETIRADO (soft-clip muda loudness/timbre — regressão funcional); direção alternativa: lock(_gate) de MixInto cobre TODO o processamento (risco de inversion; _fade stateful fora do lock correria com SetTarget); medir p99 de MixInto vs LatencyMs=100 antes de otimizar | qa-performance + qa-interface |
| PERF-05 | AngryLiveStateWriter grava a cada 5 s durante sessão Angry (~720 escritas/h) (AngryLiveStateWriter.cs:17-18,100-136) | média | PROPOSTA — TST-05: PomodoroContinuity re-lê/desserializa o snapshot a cada tick no dispatcher (PomodoroNormalSessionStore.cs:23); WriteAsync existe mas Flush(true) segue no pool; Flush() avança _signature mesmo em falha; medição só com fake de I/O (CI não mede disco real) | qa-performance + qa-testes |
| PERF-06 | SettingsTamperWatch: polling FileInfo a cada 2 s durante sessão Angry (SettingsTamperWatch.cs:11,34-42) | média | PROPOSTA | qa-performance |
| PERF-07 | Um System.Threading.Timer novo por armamento → churn de alocação a 1 Hz no Pomodoro (SystemIslandScheduler.cs:15-36) | baixa | PROPOSTA | qa-performance |
| PERF-08 | Update check a cada 6 h em background com delay 30 s — custo irrelevante (GitHubUpdateService.cs:20-21) | baixa | INFORMATIVA | qa-performance |
| PERF-09 | ProcessRenderMode=SoftwareOnly: trade-off CPU/GPU em 120/144 Hz (App.xaml.cs:107-110) | baixa | RISCO A MEDIR — remoção do blur RETIRADA; flag A/B por LAUNCH (propriedade process-wide), 4 combinações (blur on/off × SoftwareOnly/Default), p50/p95/p99 frame time + ETW/PresentMon + WS/handles para validar "60 MB/1.200"; hipótese aberta: DWM pode manter software para layered window mesmo com Default | qa-performance + qa-interface |
| PERF-10 | Vários DispatcherTimers coexistem com widgets visíveis; custo agregado não medido | baixa | PROPOSTA | qa-performance |
| PERF-11 | Watchdog de 5 s no OnExit pode matar antes do flush de persistência (App.xaml.cs:829-837) — converge com TST-08 | baixa | PROPOSTA | qa-performance |
| PERF-12 | PerformanceMonitor/Weather: amostragem oportunista correta (padrão a preservar); risco se alerts.Enabled default ligado | informativa | — | qa-performance |
| PERF-13 | FullscreenDetector: SHQueryUserNotificationState é RPC shell SÍNCRONO no despacho OUTOFCONTEXT da thread de UI — Explorer travado pode congelar a ilha por segundos; catch trata exceção, não bloqueio (FullscreenDetector.cs:14-16,102-124,182; WindowInspection.cs:29) | média | PROVÁVEL (análise; runtime pendente) — fix convergente: remover QUNS do caminho quente (resolve UI-03+WIN-04) ou offload para worker com await+timeout; APROVAÇÃO DE PRODUÇÃO pendente | qa-windows + qa-performance |
| WIN-01 | Mutex de instância única abandonado impede relançamento após crash/watchdog (OverlayWindowService.cs:89-97, App.xaml.cs:103-105) | alta | CONFIRMADA estática; direção de correção VALIDADA por docs .NET (new Mutex(false,name,out createdNew) + WaitOne(0); quem trata AbandonedMutexException passa a possuir) — refinamento do qa-windows ("construtor lança") REFUTADO (construtor não espera mutex existente) e alegação do qa-testes ("2 threads do mesmo processo adquirem") REFUTADA (thread affinity); verificar ReleaseMutex em SingleInstanceGuard.cs:105 | qa-windows + qa-testes |
| WIN-02 | Script de update mata instâncias por Path — inclusive guardian e sessões de outros usuários; janela de corrida (UpdateRules.cs:122) | alta | PROPOSTA | qa-windows |
| WIN-03 | Exclusão de captura NÃO implementada: ilha aparece em Print Screen/Snipping/Game Bar/OBS/Teams/Discord (README.md:89; zero `SetWindowDisplayAffinity` em src/ — CONFIRMADO) | alta | CONFIRMADA estática (ausência no código) | qa-windows |
| WIN-04 | FullscreenDetector: falso negativo em jogo elevado/borderless e falso positivo em span mode (FullscreenDetector.cs:102-124,151-174) | média-alta | PROPOSTA | qa-windows |
| WIN-05 | Fullscreen não reavaliado em mudança de resolução/monitor/DPI (App.xaml.cs:437,742; FullscreenDetector.cs:61-66) | média | PROPOSTA | qa-windows |
| WIN-06 | Posição salva em pixels físicos; reindexação de monitores move a ilha (IslandWindow.xaml.cs:634-654, MonitorService.cs:39-41) | média | PROPOSTA | qa-windows |
| WIN-07 | Surface refresh pós-sleep é mitigação empírica (1,5 s + 6 s) sem telemetria (IslandWindow.xaml.cs:58-61,207-242) | média | PROPOSTA | qa-windows |
| WIN-08 | Watchdog OnExit pode abortar flush de estado/log e competir com updater (App.xaml.cs:829-866, UpdateRules.cs:121) — CONVERGE com TST-08 e PERF-11 (3 agentes independentes) | média | PROPOSTA (triangulada) | qa-windows |
| WIN-09 | "Start with Windows" via Run key: caminho não é reparado; UI reporta ativado mesmo com entrada órfã (OverlayWindowService.cs:37-72) | média | PROPOSTA | qa-windows |
| WIN-10 | Virtual desktop lock usa COM não documentado, validado só na build 26300; polling 500 ms (VirtualDesktopComInterop.cs:5-7, AngryDesktopLock.cs:20-21) | média | PROPOSTA (dependente de versão) | qa-windows |
| WIN-11 | RDP connect/disconnect/logoff sem Nudge — surface em branco após sessão remota (App.xaml.cs:744-748) | baixa-média | PROPOSTA | qa-windows |
| WIN-12 | Z-order em Win+D/fullscreen exclusivo sem reassert contínuo (OverlayWindowService.cs:14-34) | baixa-média | PROPOSTA (não garantido) | qa-windows |
| WIN-13 | Hit-test por convenção XAML, sem WS_EX_TRANSPARENT (IslandWindow.xaml:6-18) | baixa | REFUTADA (docs Win32: alfa 0 deixa o mouse passar em layered window; WS_EX_TRANSPARENT ignoraria a forma e mataria os cliques DA ILHA — mecanismo atual correto; qa-interface refutou com XAML; resta hipótese menor: quinas AA com alfa parcial) | qa-windows (refutada por qa-interface + docs) |

Convergências independentes (aumentam confiança): watchdog de exit (TST-08 = PERF-11 = WIN-08); detecção de fullscreen (UI-03 ≈ WIN-04, ângulos complementares — sistêmico vs. falsos negativos); dark title bar/tema claro (UI-06 ≈ nota do qa-windows).

Nota positiva (qa-performance): base de código incomumente cuidadosa com teardown de timers e unsubscription (geração de one-shots, Dispose consistente); nenhum vazamento evidente por inspeção.

Estados: CONFIRMADA / PROVÁVEL / HIPÓTESE / REFUTADA / BLOQUEADA (descobertas nascem como proposta e avançam na validação da Fase 6).

Caveat de commit RESOLVIDO pelo orquestrador: o estado auditado = commit `5239323` + WIP "controles do Pomodoro" (15 arquivos modificados, +358/−35; novos: `PomodoroContinuity.cs`, `PomodoroNormalSessionStore.cs`, `PomodoroFreeFocusStore.cs` e testes). Achados que citam esses arquivos refletem o WIP.

Sessões (reuso obrigatório — nenhuma reiniciada para entregar mensagem):
- qa-interface: `ses_e1bdf217affeS2Cbna1FKC9lOD` — FASE 2 RESPONDIDA (respondeu PERF-03/04/09 e WIN-13/TST-01; contestou WIN-04 span e PERF-09 sem medição)
- qa-performance: retransmissão em sessão nova `ses_e1bd33e7cffd9tzsbd6XCuVZO5` — FASE 2 RESPONDIDA (retirou remoção do blur e cap de geradores; aceitou 20 Hz + epsilon; contestou if(changed) com evidência; desenhos de medição A/B; pergunta: SHQueryUserNotificationState = RPC síncrono ao explorer?)
- qa-windows: `ses_e1bdf2170ffefb1IM4ZxQ1xgIe` — FASE 2 RESPONDIDA (refutou premissa do UI-02 → bug parcial; confirmou QUNS sistêmico; arbitrou dark title bar; validou direção do fix WIN-01; contestou UI-04 e TST-04)
- qa-testes: `ses_e1bdf216effed5N3Upd6cnYU20` — FASE 2+3 RESPONDIDA (red team completo: SoakRunner cego a CPU CONFIRMADO via grep; correções podem falhar; testes discriminadores propostos)

Pendências de leitura declaradas (para rodada futura): qa-interface (IslandCoordinator integral, ShelfView, UnlockWindow, NativeMethods); qa-performance (CounterGpuReader, CpuUsageReader, PerformanceWiring, SoakRunner); qa-windows (IslandStateReducer.cs:102, SettingsWindow, WindowPlacement); qa-testes (grafo DI/ServiceRegistrationTests, CounterStore, stores de schedule).

## Fases

- [x] 1. Investigação independente (4 sessões em paralelo — 47 descobertas)
- [x] 2. Confronto técnico (4 interações obrigatórias + arbitragens por docs oficiais)
- [x] 3. Red team de testes (UI-01, WIN-01, TST-01, PERF-01 quebradas com condições de falha e testes discriminadores)
- [x] 4. Consenso por evidências (classificações no board; divergências registradas)
- [x] 5. Implementação de testes (lote executável sem produção: 2 criados em QaRound1Tests.cs; TST-01/TST-02 BLOQUEADOS — seams não aprovados: usuário decidiu auditoria sem mudanças de código)
- [x] 6. Validação cruzada (dotnet test real: 2/2 passaram, 45 ms)
- [x] 7. Relatório final (latest-report.md) — auditoria encerrada; nenhuma alteração em `src/`
