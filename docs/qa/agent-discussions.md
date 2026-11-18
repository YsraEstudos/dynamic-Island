# Discussões entre Agentes — Dynamic Island

Registro das trocas retransmitidas pelo orquestrador (mecanismo: sessões de subagentes preservadas; sem reinício de sessão para entregar mensagem).

## Rodada 1 — Fases 2+3 (respostas registradas — retransmissões reais via sessões preservadas)

| DE | PARA | Assunto | Resultado |
|----|------|---------|-----------|
| qa-performance | qa-interface | PERF-03, PERF-04, PERF-09 | RESPONDIDO por interface: 20 Hz ok / 15 Hz rejeitado sem medição; incrementos rejeitados (ordem por foreground); cap de geradores rejeitado (timbre); SoftwareOnly mantido sem medição; **RenderMode por janela não existe** |
| qa-windows | qa-interface | WIN-13 (hit-test) | REFUTADO por interface + docs Win32 (alfa 0 passa; WS_EX_TRANSPARENT mataria cliques da ilha) |
| qa-testes | qa-interface | TST-01 (guard na UI) | Confirmado: sem guard na UI; correção é do Core (atômico sob _gate); guard de UI frágil (Play no-op pode não emitir Changed) |
| qa-interface | qa-performance | UI-08 (contestação blur), UI-01 (timer 20 fps) | RESPONDIDO: remoção do blur RETIRADA (aceita a contestação); flag A/B aceita com emenda: por LAUNCH (process-wide), 4 combinações blur×render, não 2; timer 50 ms: concorda não mexer antes de medir (guards de no-op já existem :125-148; intervalo casado com typing 55 ms/caractere — 100 ms daria ~1,8 caracteres/tick "escada"); desenho de medição por fase (entrada/meio/saída dos 6 s) |
| qa-testes | qa-performance | TST-05 (I/O save a cada 5 s) | RESPONDIDO: p99<1 ms em NVMe = aceitável; >8–16 ms em HDD/OneDrive = stall perceptível a cada 5 s; WriteAsync existe (AtomicJsonFile.cs:24-41) mas Flush(true) segue no pool — desloca o stall, não elimina; regressão SÓ com fake de I/O injetado (CI não mede disco) |
| qa-windows | qa-performance | WIN-10/WIN-05 (custo polling COM 500 ms) | RESPONDIDO: correção do enquadramento — FullscreenDetector é event-driven, NÃO polling; medição desenhada por build (22H2→26300+) com/sem alternância; pergunta devolvida: SHQueryUserNotificationState = RPC síncrono ao explorer? (rodada 2 em curso) |
| qa-performance | qa-interface | PERF-03 (contesta if(changed)) + UI-08 (emendas A/B) | RESPONDIDO (rodada 2): interface RETIRA a alegação de mitigação — `SequenceEqual` quase nunca é igual com áudio ativo (AppAudioSession record com Peak mutado a cada tick, :297-303), então o if quase nunca suprime nem o raise; consenso: otimizar INTERNAMENTE ao service (delta de Peak com o mesmo PeakSmoother), sem mudar o contrato `IReadOnlyList<AppAudioSession>`; aceita A/B por launch (4 células) e acrescenta critério de NITIDEZ na medição (docs/architecture.md:13 pode ser violado por Default+blur-off mesmo ganhando FPS) |
| qa-performance | qa-windows | SHQueryUserNotificationState RPC síncrono? | RESPONDIDO (rodada 2): por EVENTO (não polling — FullscreenDetector.cs:12); sim, RPC shell síncrono; o hook é WINEVENT_OUTOFCONTEXT e o despacho ocorre no message pump da UI (:14-16, App.xaml.cs:176) — se o Explorer travar, a thread de UI congela na chamada; `catch` em Evaluate (:84-88) trata exceção, não bloqueio; mitigação proposta: remover QUNS do caminho quente (resolve UI-03+WIN-04+este risco) ou offload para worker com await+timeout (nunca Wait na UI). Aprovação de produção pendente do usuário |
| qa-interface | qa-windows | UI-02, UI-03, UI-06, UI-09 | RESPONDIDO: UI-02 → bug parcial (premissa "DIPs do sistema" refutada; cursor OK; transição erra — AGUARDA runtime); UI-03 → confirmada (QUNS sistêmico; API: DWMWA_EXTENDED_FRAME_BOUNDS + MonitorFromRect; QUNS rebaixado a hint); UI-06 → DWM aplica, decisão de produto, fallback 19 dead code; UI-09 → InvalidateVisual não resolve; fix: SWP_FRAMECHANGED em KeepOnTop + eventos reais (PBT_APMRESUMESUSPEND, WTS_SESSION_UNLOCK, WM_DPICHANGED, WM_DISPLAYCHANGE) |
| qa-testes | qa-windows | WIN-01 (Local\ vs Global\) | RESPONDIDO: Local\ correto e intencional (FUS); Global\ seria pior (impede 2º usuário + SeCreateGlobalPrivilege); fix preserva anti-multi-instância; refinamento "construtor lança AbandonedMutexException" REFUTADO por docs .NET |
| qa-performance | qa-testes | GLOBAL (SoakRunner), PERF-05 (timers órfãos) | RESPONDIDO: Soak mede WS/GC/handles/threads mas NÃO CPU (CONFIRMADO por grep — TotalProcessorTime ausente); PERF-05 sem teste de desligamento; bônus: Flush() ignora retorno de Save e avança _signature mesmo em falha |
| qa-interface | qa-testes | UI-02, UI-04, UI-01, UI-07/10 (redes de segurança) | RESPONDIDO: RepositionDpiTests (STA offscreen, oracle puro); par exclusivo UrgentNotice (interface vs contrato); TransitionWindow sem asserção de foco (teste STA); clock-jump tests faltando |
| qa-windows | qa-testes | WIN-01/03/07/12 (M vs A) | RESPONDIDO: (a) A p/ semântica do mutex + M p/ teardown; (b) M; (c) M; (d) A no nível Core (CoordinatorTests já cobre) + M p/ shell real. Instrumentação manual aceita COM CONDIÇÃO (registro + par A/M) |

## Red team (Fase 3) — resultados

| Alvo | Veredito do red team |
|------|---------------------|
| UI-01 fix | `ShowActivated=False` não impede empilhamento Topmost; overlay pequeno pode ficar ilegível; remover EscapeKeyWatcher global deixa SEM dismiss por teclado (janela sem foco não recebe KeyDown); suprimir em fullscreen elimina justamente o aviso de fim de foco. Teste discriminador: `Transition_window_does_not_steal_focus_but_keyboard_dismiss_still_works` |
| WIN-01 fix | Direção validada por docs (WaitOne(0) + AbandonedMutexException = posse). Cuidados: ReleaseMutex por não-dono lança ApplicationException (verificar SingleInstanceGuard.cs:105); janela de corrida com watchdog (2 ícones por segundos — mitigável com lock file + PID) |
| TST-01 fix | Atomicidade resolve TOCTOU, NÃO debounce: cliques sequenciais legítimos ainda devem pausar; mover StartPlan para dentro de _gate é perigoso (chama _settings() sob lock e dispara Changed :250 → reentrância/deadlock). Teste discriminador: Play-then-Pause rápido ainda pausa |
| PERF-01 fix | done.Wait(timeout) ainda bloqueia até o teto (hitch permanece); estado "iniciando" pode parecer "tocando"; callback tardio após Stop = playback zumbi. Teste: fake IFocusAudioOutput sinaliza após 2 s — retorno < limiar e nenhuma mutação pós-Stop |

## Divergências não resolvidas (sem nova evidência)

1. **WIN-04 span mode**: qa-interface contesta mexer na geometria de `CoversMonitor` (janela que cobre o monitor da ilha = verdadeiro positivo; defeito real é `FullscreenChanged(bool)` sem índice de monitor) — qa-windows mantém falso positivo em span. Pendente: evidência em Windows real.
2. **PERF-04 cap de geradores vs lock**: RESOLVIDO — cap retirado por consenso (soft-clip muda timbre = regressão funcional); direção acordada: medir p99 de MixInto vs LatencyMs=100 ANTES de mexer no lock (_fade stateful fora do lock correria com SetTarget — incluir fade no snapshot).
3. **UI-08 / PERF-09 (SoftwareOnly e blur)**: desenho de medição A/B acordado (por launch, 4 combinações, p50/p95/p99 frame time, ETW/PresentMon, WS/handles) — decisão do usuário; hipótese aberta do qa-performance: DWM pode manter software para layered window mesmo com Default.
4. **UI-04**: decisão de produto (fila de urgentes pós-fullscreen) — para o usuário.
5. **if(changed) mitiga o custo?**: RESOLVIDO na rodada 2 — interface retirou a alegação (SequenceEqual quase nunca é igual com áudio ativo); consenso em otimizar internamente ao service (delta de Peak), contratos preservados. Também RESOLVIDA na rodada 2: a pergunta do RPC do `SHQueryUserNotificationState` (sim, shell síncrono + despacho OUTOFCONTEXT na thread de UI) — a correção proposta é de produção e aguarda aprovação do usuário.

Teto de rodadas respeitado: todos os confrontos fecharam em ≤2 rodadas; os itens restantes são decisões de produto (usuário) ou medições a executar.

Formato registrado por mensagem: DE / PARA / ASSUNTO / DESCOBERTA / EVIDÊNCIA / HIPÓTESE / PERGUNTA OU CONTESTAÇÃO / RESPOSTA SOLICITADA. Arbitragens do orquestrador (docs oficiais): PointToScreen=physical; construtor Mutex não espera mutex existente; AbandonedMutexException via WaitOne e o tratador passa a possuir; alfa 0 click-through em layered window; TotalProcessorTime ausente do SoakRunner.
