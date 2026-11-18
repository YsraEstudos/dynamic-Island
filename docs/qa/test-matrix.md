# Matriz de Testes — Dynamic Island

Legenda: A = automatizável no ambiente atual; M = exige Windows real/hardware/interação manual.
Estado: PROPOSTO / CRIADO / EXECUTADO (resultado) / BLOQUEADO (motivo).

| Prioridade | Área | Teste | Tipo | Suíte de destino | Estado |
|------------|------|-------|------|------------------|--------|
| 1 | Pomodoro e temporização | TST-01: `Rapid_double_Play_does_not_restart_a_fresh_plan` | concorrência/eventos | tests/Island.Core.Tests/PomodoroTimerTests.cs | BLOQUEADO (exige seam em produção — não aprovado: usuário decidiu auditoria sem mudanças de código; rascunho pronto) |
| 1 | Pomodoro e temporização | TST-02: `Concurrent_engage_does_not_reset_the_first_locked_plan` | concorrência/eventos | tests/Island.Core.Tests/AngryPomodoroTests.cs | BLOQUEADO (exige seam em produção — não aprovado; rascunho pronto) |
| 1 | Pomodoro e temporização | TST-03: `Concurrent_toggle_converges_to_a_single_consistent_state` | concorrência | tests/Island.Core.Tests/PomodoroTimerTests.cs | PROPOSTO |
| 2 | Suspensão e retomada | TST-04: `Clock_jump_without_TimeChanged_still_reconciles_block` | simulação de eventos | tests/Island.Core.Tests/PomodoroWeeklyWindowTests.cs | PROPOSTO |
| 3 | Ciclo de vida e persistência | TST-06: `Normal_restore_after_angry_restore_leaves_controls_unlocked` | integração | tests/Island.Windows.Tests/PomodoroContinuityTests.cs | PROPOSTO |
| 3 | Ciclo de vida e persistência | TST-07: `Angry_live_roundtrip_preserves_free_focus_identity` | unidade | tests/Island.Windows.Tests/PomodoroContinuityTests.cs | PROPOSTO |
| 3 | Ciclo de vida e persistência | TST-10: `Adjust_minutes_inside_a_plan_has_a_documented_effect_on_later_cycles` | unidade | tests/Island.Core.Tests/PomodoroPlanControlTests.cs | PROPOSTO |
| 4 | Eventos Windows | TST-09: `NextOccurrence_across_a_DST_boundary_keeps_local_wall_time` | unidade | tests/Island.Core.Tests/PomodoroScheduleTests.cs | PROPOSTO |
| 8 | Performance e vazamentos | TST-05: `Save_after_corrupt_file_preserves_it_and_reports_failure` + contador de I/O por minuto | integração | tests/Island.Windows.Tests/PomodoroNormalSessionStoreTests.cs | PROPOSTO |
| — | Watchdog de exit | TST-08: sem seam injetável — verificação manual/instrumentada | manual | — | BLOQUEADO (sem infra) |
| 1 | Pomodoro | Discriminador TST-01 `Play_then_immediate_pause_still_pauses_and_keeps_the_plan_progress` (atomicidade ≠ debounce; cliques sequenciais legítimos ainda devem pausar) | unidade determinística | tests/Island.Core.Tests/QaRound1Tests.cs | **EXECUTADO: PASSOU** (dotnet test 2026-11-16, 2/2, 45 ms — comportamento sequencial atual correto; fix por debounce quebraria este teste) |
| 2 | Suspensão e retomada | `Wall_clock_jump_forward_and_backwards_does_not_change_remaining` (salto de relógio de parede ±2 h não injetado; Remaining é função pura do clock monotônico) | unidade determinística | tests/Island.Core.Tests/QaRound1Tests.cs | **EXECUTADO: PASSOU** (dotnet test 2026-11-16, 2/2, 45 ms) |
| 2 | Suspensão e retomada | `TimeToFinish_matches_forecast_after_adjust_and_long_break` | propriedade | tests/Island.Core.Tests/PomodoroForecastTests.cs | PROPOSTO |
| 3 | Ciclo de vida | `Second_acquire_in_same_process_fails_and_abandoned_mutex_is_reclaimed` (protege fix WIN-01) | integração | tests/Island.Windows.Tests/SingleInstanceGuardTests.cs | PROPOSTO |
| 5 | Multi-monitor e DPI | `Centre_of_monitor_X_positive_DPI2_lands_on_expected_device_pixels` (protege UI-02) | unidade STA | tests/Island.Windows.Tests/RepositionDpiTests.cs | PROPOSTO |
| 6 | Transparência e renderização | `Transition_window_does_not_steal_focus_but_keyboard_dismiss_still_works` (protege UI-01) | integração STA | tests/Island.Windows.Tests/PomodoroTransitionWindowTests.cs | PROPOSTO |
| 4 | Eventos Windows | Par exclusivo do UI-04: `...is_dropped_by_current_reducer` + `...is_shown_per_contract` (força decisão de produto) | unidade | tests/Island.Core.Tests/UrgentNoticeTests.cs | PROPOSTO — NÃO APLICÁVEL (usuário manteve o comportamento atual em 2026-11-16) |
| 8 | Vazamentos | Soak CPU: amostrador externo de `TotalProcessorTime` (SoakRunner não mede CPU — CONFIRMADO por grep) | integração | tests/Island.Windows.Tests/SoakRunnerTests.cs | PROPOSTO |
| 3 | Persistência | `Session_end_stops_periodic_write_and_guardian` + `No_orphan_one_shot_after_session_end` + `Failed_save_does_not_advance_signature` (PERF-05) | simulação de eventos | tests/Island.Windows.Tests/AngryLiveStateWriterTests.cs | PROPOSTO |
| 8 | Performance | `Start_returns_without_blocking_and_late_completion_cannot_resurrect_after_Stop` (protege fix PERF-01) | unidade (fake IFocusAudioOutput) | tests/Island.Core.Tests/Tools/FocusSounds/ | PROPOSTO |
| 6 | Transparência e renderização | Medição A/B acordada: 4 células (blur on/off × SoftwareOnly/Default) + timer 50 ms do interlude — p50/p95/p99 frame time, ETW/PresentMon, NITIDEZ em 100/150/200% × 60/144 Hz | manual (M) | — | PROPOSTO (protocolo no log de discussões) |
| 4 | Eventos Windows | Offload do SHQueryUserNotificationState + GetProcessName fora da thread de UI (protege PERF-13) | integração STA | tests/Island.Windows.Tests | PROPOSTO (fix não autorizado — auditoria sem mudanças de código) |

Nota do reconhecimento CONFIRMADA pelo qa-windows (WIN-03): `SetWindowDisplayAffinity`/`WDA_EXCLUDEFROMCAPTURE` **não existe em `src/`** (zero ocorrências). README.md:89 documenta que o overlay aparece na captura — comportamento de produto, não bug; a área 7 permanece "não implementada" até decisão do usuário sobre implementar exclusão (disponível desde Windows 10 19041, mínimo do TFM — mas sem garantia universal em GDI/OBS/Teams/Discord).
