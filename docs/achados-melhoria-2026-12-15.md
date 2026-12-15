# Achados de melhoria — 15/12/2026

Auditoria complementar ao `notes-roadmap.md` e à `auditoria-refatoracao-2026-12-11.md`.

Cinco auditorias independentes (arquitetura, performance, UI/UX, integração Windows, testes)
varreram `src/Island.App`, `src/Island.Core`, `src/Island.Windows`, `src/SysGuard` e `tests/`.
Cada uma recebeu os dois documentos acima como **base proibida de repetição**: item já planejado
lá foi descartado, não reescrito. O resultado são **58 achados brutos, 56 únicos** — dois pares
foram fundidos por descreverem o mesmo defeito por ângulos diferentes (multi-monitor e o caminho
de fechamento da janela de notas). Desses, dois são P0.

## Como ler isto

- `arquivo:linha` refere-se à árvore local em 15/12/2026; números podem andar com o código.
- Cada achado tem **Correção** e **Esforço** (P/M/G), para virar tarefa sem nova análise.
- Itens marcados `[arch]`, `[perf]`, `[ui]`, `[win]`, `[qa]` indicam a auditoria de origem.
- Onde duas auditorias chegaram no mesmo ponto, o item está unificado e anotado como **fundido**.
- Nada aqui substitui o roadmap de notas: é o que ele **não** cobre.

## O que foi descartado por já estar planejado

Para auditoria da deduplicação — estes temas foram reconhecidos e deliberadamente omitidos:

- Contrato `INotesStore` por operação, `expectedRevision`, migração v1→v2, diário de rascunho,
  backup com restauração testada, lixeira/Undo, limites de disco cheio (roadmap v0.5).
- Ilha ociosa composta, segmentos clicáveis, largura 240 DIP, modo discreto por sessão bloqueada,
  `AutomationProperties` por segmento (roadmap v0.6).
- Lembretes com identidade de ocorrência, DST, `AppNotificationManager` sem MSIX (roadmap v0.7).
- Parser de captura, anexos seguros, templates, extração do editor de Quick Notes (roadmap v0.8).
- Markdown com fonte única, tags, busca indexada, histórico, links por Id (roadmap v0.9).
- `IslandSettings.Equals/GetHashCode` manuais e o risco de setting nova ficar fora dos dois.
- `SaveAsync(coleção)` reescrevendo `notes.json` inteiro; busca LINQ por tecla; metas p95.
- `App.xaml.cs` monolítico (auditoria 05), `ShelfView` (15), posicionamento do `IslandWindow` (16),
  `ShelfContext` (17), `QuickNotesViewModel` (19), `FileActionService` (21), widgets/timers (22),
  observação Win32 compartilhada (23), `DevicesForm` (24), três suítes no entry point (25).
- `FocusAudioOutput.Call` sem timeout (06), semântica de encerramento da captura (07), fila de
  clipboard do remoto (08), dono da sessão Pomodoro (09), transporte do telefone (10),
  watchdog Tampermonkey (11), instalador do SysGuard (12), desmonte do Connect (13/14).
- Updater como transação recuperável (02) e resultado de save de settings (03) — já implementados
  na árvore local (`UpdateHandshake`, `SaveFailed`); resta o gate de testes (item 5 abaixo).
- Limitações já registradas em `stability-checklist.md:30-32` (leitura fora do lock em
  `IslandCoordinator.Start`, handler de `StateChanged` que aborta a fila, `HideInFullscreen`
  reavaliado só no próximo evento).

---

# P0 — dois itens

## 1. O teste de DI não exercita os delegates factory — a classe de bug da v0.4.12 continua possível `[arch]`

- **Onde:** `tests/Island.Windows.Tests/ServiceRegistrationTests.cs:21-22` monta o provider com
  `ServiceProviderOptions { ValidateOnBuild = true }`; produção em
  `src/Island.App/Composition/ServiceRegistration.cs:121` retorna `s.BuildServiceProvider()` puro.
  Os registros reais são factories: `ServiceRegistration.cs:133-134` (`sp => new
  QuickNotesWindowManager(...)`), `:287-305` (`ShelfContext` com ~20 `GetRequiredService` dentro
  da lambda).
- **Problema:** `ValidateOnBuild` percorre apenas dependências de **construtor**. Um
  `GetRequiredService` dentro de delegate só explode na resolução. O smoke do `release.ps1`
  resolve o grafo do startup em ~3 s e não toca em serviço resolvido sob demanda.
- **Impacto:** esquecer um registro numa factory compila, o teste dedicado passa, e o app quebra
  ao abrir a janela/serviço afetado — **depois** de publicado. É exatamente o incidente da v0.4.12.
- **Correção:** no teste, resolver os singletons registrados com `ImplementationFactory` (modo
  demo) e falhar se algum `GetRequiredService` interno não existir; reduzir factories de dois
  níveis (`ShelfContext`) a injeção por construtor onde não houver `Func<>`.
- **Esforço:** M

## 2. Assinante de `Changed` do Pomodoro pode derrubar o processo e engolir a transição `[qa]`

- **Onde:** `src/Island.Core/Pomodoro/PomodoroTimer.cs:584-590` (`OnTick` chama `RaiseChanged()`
  antes de `PhaseCompleted`/`Transitioned`, sem `try/catch`); `:199-217` (`Start`/`Pause`/`Reset`
  chamam `RaiseChanged()` mesmo após `Dispose`); `src/Island.Core/Application/SystemIslandScheduler.cs:52`
  (callback de `Timer`, sem catch).
- **Problema:** exceção de assinante escapa pelo callback do threadpool; no mínimo pula
  `Transitioned`.
- **Cenário que quebra:** um assinante tardio lança no tick que completa a fase → o estado já virou
  Break, mas `AngryPomodoro.OnTransitioned` (`AngryPomodoro.cs:31`) e o handler de som/interlúdio
  (`App.xaml.cs:509`) nunca rodam; o lock do Angry fica errado até a próxima transição.
- **Correção:** envolver `RaiseChanged` em `try/catch` com log por assinante; garantir que
  `PhaseCompleted`/`Transitioned` rodem independentemente; ignorar chamadas pós-`Dispose`.
- **Teste que falta:** `ThrowingChangedSubscriber_DoesNotSuppressTransition_OrCrashScheduler` e
  `ControlCallsAfterDispose_DoNotRaiseChanged`.
- **Esforço:** P

---

# P1 — o que dói no uso diário

## 3. `release.ps1` não roda testes e não retoma publicação interrompida `[arch]`

- **Onde:** `release.ps1:54` (`dotnet publish` direto, sem `dotnet test`); `:83-93`
  (`git push` → `git push $tag` → `gh release create`, sequencial, sem `try`); `:29` (reexecução
  sobe a versão de novo).
- **Problema:** a parte pré-commit foi corrigida (árvore limpa, smoke), mas falha no push da tag
  deixa commit órfão no remoto; falha no `gh release create` deixa tag sem Release; e o gate de
  testes vive só no `CLAUDE.md`, na disciplina do operador.
- **Correção:** rodar `dotnet test DynamicIsland.slnx` no script antes do publish (com `-SkipTests`
  explícito) e tornar o pós-commit retomável: se commit/tag da versão já existirem no remoto,
  reusar em vez de bumpar.
- **Esforço:** M

## 4. `Trace.*` cai no vazio no build publicado `[arch]`

- **Onde:** 11 chamadas em 8 arquivos — ex. `src/Island.Core/Application/IslandCoordinator.cs:260`,
  `src/Island.Windows/Pomodoro/JsonPomodoroScheduleStore.cs:56`,
  `JsonAngryResumeStore.cs:26,48`. O log real é Serilog para arquivo (`App.xaml.cs:191-194`) e não
  existe nenhum `TraceListener` em `src/`.
- **Problema:** falha ao salvar agendamento ou sessão Angry, e subscriber que lança no coordinator,
  vão para o listener padrão (console/debugger) e nunca chegam ao `island-*.log` que o suporte lê.
- **Impacto:** "meu agendamento sumiu" e "o Angry não retomou" sem rastro diagnosticável — e a
  própria `stability-checklist.md:31` descreve esse caminho invisível.
- **Correção:** um listener no startup do App encaminhando `Trace.*` ao Serilog resolve os 8
  arquivos de uma vez; alternativa é injetar `ILogger` nos stores, como
  `JsonGuardPunishmentStore.cs:13` já faz.
- **Esforço:** P

## 5. Janela de notas pode ficar zumbi (desabilitada para sempre) `[arch]` · **fundido** com `[qa]` 6

- **Onde:** `src/Island.App/Shell/QuickNotesWindow.xaml.cs:286-314` — `Surface.IsEnabled = false`
  (`:294`) só é restaurado no caminho `SaveState == Error` (`:300`); o `finally` (`:311-314`) só
  reseta `_closeAttemptInProgress`. `QuickNotesWindowManager.cs:106` reutiliza a mesma instância.
- **Problema:** se `FlushPendingSaveAsync()` (`:297`) ou `_morph.CloseAsync()` (`:307`) lançar, a
  exceção sai por `async void`, a janela fica desabilitada e o manager a devolve nas próximas
  aberturas.
- **Segunda faceta (qa):** `OnWindowClosing` chama `_viewModel.FlushPendingSaveAsync()` direto, sem
  esperar comandos em voo nem `_beginNewInProgress` — o `FlushPendingSaveAsync()` da janela
  (`:104-121`), que faz isso e é usado no shutdown, é ignorado. Store bloqueado + `BeginNew` em voo
  + Esc → continuação roda sobre VM órfã e o debounce de 450 ms pode gravar depois do fechamento.
- **Correção:** um único caminho de fechamento: drenar comandos com deadline, `try/finally`
  restaurando `IsEnabled` quando a janela não fechar, e log de exceção em vez de silêncio.
- **Teste que falta:** `ClosingDuringBeginNew_DoesNotWriteAfterClose_OrLosesCaptureText`.
- **Esforço:** M

## 6. Abertura das janelas WinForms do Connect tem corrida de duas instâncias `[arch]`

- **Onde:** `src/Island.App/Shell/SysGuardHost.cs:316-353` — o lock protege a leitura de
  `_devicesForm`, mas a atribuição acontece depois na thread STA: `:368-369`. Mesmo padrão em
  `OpenPreview` (`:394-427`).
- **Problema:** entre `thread.Start()` e a atribuição, uma segunda chamada enxerga `null` e abre
  outra janela com os mesmos settings/identity/peers.
- **Cenário que quebra:** dois cliques rápidos em "Dispositivos" → duas `DevicesForm` disputando o
  mesmo `PeerStore`.
- **Correção:** flag `_devicesOpening`/`_previewOpening` marcada sob `_formsLock` antes do `Start()`
  e limpa em `FormClosed` e no `catch`.
- **Esforço:** P

## 7. Watchdog da extensão de bloqueio relê perfis inteiros a cada 10 s, para sempre `[perf]`

- **Onde:** `App.xaml.cs:322` (`guardWatchdog.Start()` incondicional, fora de `--demo`);
  `src/Island.Windows/Focus/GuardExtensionWatchdogService.cs:16` (`Interval = 10 s`), `:135`
  (`_repairFiles`), `:139` (`_inspect()`); `BrowserProfileReader.cs:45` lê `Secure Preferences` e
  `Preferences` de **todos** os perfis de Edge e Chrome; `GuardExtensionFiles.cs:52` compara byte a
  byte cada arquivo da extensão.
- **Problema:** só um perfil é exigido (`GuardExtensionWatchdogService.cs:68`
  `RequiredProfiles = [("Edge","Default")]`), mas o ciclo lê todos. O primeiro `Check()` roda
  síncrono na thread chamadora (UI).
- **Custo:** 360 ciclos/hora; ordem de MB lidos e parseados por ciclo, com a ilha ociosa.
- **Correção:** `stat` (mtime/tamanho) a cada ciclo e releitura só quando algo mudou; ler apenas o
  perfil requerido; `Repair()` só no `Start()` e quando a pasta divergir.
- **Como medir:** contagem de `ReadFile` em `Edge\User Data` no ProcMon em 10 min idle; `Stopwatch`
  em volta de `Check()`.
- **Esforço:** P

## 8. Checkpoint do Pomodoro grava síncrono na UI thread a cada 5 s, relendo o arquivo `[perf]`

- **Onde:** `src/Island.App/Shell/PomodoroContinuity.cs:34` (`DispatcherTimer` de 5 s), `:104`
  (`Save(state)` a cada poll); `src/Island.Windows/Pomodoro/PomodoroNormalSessionStore.cs:23`
  (todo `Save` faz `File.Exists` + `Load()` antes); `AtomicJsonFile.cs:17`
  (`Flush(flushToDisk: true)` + `File.Replace` síncronos).
- **Problema:** com o foco rodando `Remaining` muda sempre, então o atalho `state == _lastSaved`
  nunca evita a escrita. São leitura + parse + serialização + flush físico na UI thread a cada 5 s.
- **Custo:** 12 escritas/min com `Flush(true)`; picos de dezenas de ms com AV/disco ocupado viram
  hitch de animação durante o foco.
- **Correção:** `Save` no thread-pool com estado capturado, remover o `Load()` de cada escrita
  (validar no `Start()`) e espaçar para 15–30 s.
- **Como medir:** p95 de `OnPoll`/`Save` na UI thread; `WRITE` em `pomodoro-session.json` no ProcMon.
- **Esforço:** P

## 9. Tick de peak do mixer (25 Hz) dispara refresh estrutural completo `[perf]`

- **Onde:** `src/Island.Windows/Audio/AudioMixerThread.cs:14` (`MeterIntervalMs = 40`);
  `WindowsAudioMixerService.cs:267` (`Publish()` recria `AppAudioSession[]`), `:290` (`Publish` no
  `OnMeterTick`); `Views/Widgets/MixerWidget.cs:104,119` (ordenação + `HashSet` + LINQ por refresh);
  `MixerRow.cs:177` (interpolação de string por linha/tick).
- **Problema:** qualquer variação de `Peak` invalida a sequência e levanta `Changed` a 25 Hz; o
  widget responde com ordenação, `HashSet`, sincronização de linhas e formatação — para atualizar
  só a barrinha.
- **Correção:** separar canal de peaks do estrutural (`Changed` só quando sessão/volume/mute
  mudam, comparação ignorando `Peak`) e atualizar só `_peakScale` por linha; formatar percentual
  apenas quando `Volume`/`Muted` muda.
- **Como medir:** `Refresh`/s e alocações/s com mixer aberto tocando.
- **Esforço:** M

## 10. `GetWindowText` cross-process síncrono na UI thread congela a ilha `[win]`

- **Onde:** `src/Island.Windows/Focus/ForegroundSiteGuard.cs:208-217`;
  `Interop/NativeMethods.Focus.cs:48-85`; `BrowserTitleReader.cs:34-56`;
  `Guardian/GuardianTitleGuard.cs:143-149`; `GameNotes/ForegroundProcessReader.cs:29-37,64`.
- **Problema:** `GetWindowTextLengthW/GetWindowTextW` são `WM_GETTEXT` cross-process e são
  chamados síncronos na thread da UI nos callbacks WinEvent. A leitura por acessibilidade roda fora
  da UI, mas sem timeout: provedor travado deixa `_reading = true` para sempre.
- **Cenário que quebra:** Chrome travado vira foreground durante um Angry → a thread de UI bloqueia
  em `WM_GETTEXT` e a ilha congela; no guardian, `EvaluateForeground` trava antes do relaunch.
- **Correção:** `SendMessageTimeout(WM_GETTEXT, ~150-250 ms)` ou mover tudo para o worker; timeout
  com abandono de geração no `BrowserTitleReader`; tirar `GetWindowTitle`/`FileVersionInfo` da
  thread do evento no game tracker.
- **Esforço:** M

## 11. Gravação de tela continua rodando com a sessão bloqueada `[win]`

- **Onde:** `src/Island.App/App.xaml.cs:1112-1129` (`SessionLock` só chama
  `PomodoroContinuity.Lock()`); `src/Island.Windows/Capture/ScreenRecorder.cs:68-82` (loop não
  checa sessão). Nenhum handler para o `CaptureController`.
- **Problema:** o suspend usa `Dispatcher.Invoke` síncrono, sem timeout, na thread do broadcast.
- **Cenário que quebra:** iniciar gravação, dar Win+L e deixar por horas → MP4 continua codificando
  a tela de bloqueio a 2–12 Mbps (vários GB).
- **Correção:** em lock/suspend iniciar `StopRecordingAsync()` sem aguardar no broadcast e não
  retomar sozinho no unlock; trocar `Invoke` por `BeginInvoke` com espera limitada.
- **Esforço:** P

## 12. COM de desktops virtuais sem gate de build, sem timeout e sem liberar RCW `[win]`

- **Onde:** `src/Island.Windows/VirtualDesktops/WindowsVirtualDesktopService.cs:8-10,103-146`;
  chamadores `Views/Widgets/PomodoroWidget.xaml.cs:605,637` (UI) e
  `src/Island.Core/Pomodoro/AngryDesktopLock.cs:21,127,142` (amostragem de 500 ms).
- **Problema:** interface não documentada validada "só no build 26300", sem checagem de build;
  `_gate` é segurado durante toda a chamada COM ao Explorer; `Enumerate` nunca libera RCW.
- **Cenário que quebra:** Explorer ocupado → clique direito na pill Angry (UI) ou sampler de 500 ms
  bloqueia sem timeout; em build futuro com vtable diferente, chamar o slot errado pode derrubar o
  processo (acesso a violação, não tratável por `catch`).
- **Correção:** thread dedicado com timeout/abandono (padrão `AudioMixerThread`), cache da lista,
  `FinalReleaseComObject` no drop, gate por build via `RtlGetVersion`.
- **Esforço:** M

## 13. Contraste abaixo de WCAG AA em texto pequeno `[ui]`

- **Onde:** `src/Island.App/Styles/Colors.xaml:16` (`TextTertiaryBrush #6E6E73`, usado a 10–11 DIP
  em `PerformanceWidget.xaml:50,63`, `FocusSoundsWidget.xaml:78`, `BudgetWidget.xaml:71` sobre
  `ShelfTileBrush #1C1C1E`); `NotesFaintBrush #5F6978` (`QuickNotesWindow.xaml:39`) sobre
  `NotesSurfaceBrush #171B23` (`:34`), a 10,5 DIP (`:553`).
- **Problema:** pares medem ≈3,3:1 e ≈3,1:1, abaixo dos 4,5:1 de texto pequeno.
- **Impacto:** rótulos de CPU/GPU, contadores e metadados ilegíveis com brilho alto, wallpaper claro
  ou baixa visão.
- **Correção:** clarear os dois tokens até ≥4,5:1 (ex.: `TextTertiary` na faixa de `#8E8E93`) e
  auditar todos os pares 10–11 DIP contra o fundo real.
- **Esforço:** P

## 14. Português e inglês misturados na mesma tela `[ui]`

- **Onde:** `SettingsWindow.xaml:315-316,328,447-517` (bloco EN) convivendo com `:529,537` (pt) na
  mesma rolagem; `IslandContextMenu.xaml:75-202` em EN com um item em pt (`:105` "Tarefas do
  foco"); `ClipboardView.xaml:60` "Nothing copied yet"; `FileTrayWidget.xaml:36` "Drop files here".
  Não há `.resx` em `Island.App`.
- **Problema:** tradução abandonada no meio das telas, strings hardcoded no XAML.
- **Impacto:** cara de produto inacabado justamente nas configurações e no menu principal.
- **Correção:** padronizar em pt-BR, traduzir os blocos EN e extrair as strings de
  Settings/ContextMenu para um dicionário único.
- **Esforço:** P

## 15. Foco de teclado invisível nas janelas secundárias `[ui]`

- **Onde:** `SettingsWindow.xaml:281` (`FocusVisualStyle={x:Null}` + gatilhos só de mouse em
  `:292-297`), mesmo padrão em `:112,144,208,235` e em `FocusTasksWindow.xaml:30,58,80`,
  `ScheduleWindow.xaml:27`, `WeeklyPomodoroScheduleWindow.xaml:27`, `UnlockWindow.xaml:27`.
- **Problema:** nenhum estilo dessas janelas tem gatilho `IsKeyboardFocused` — ao contrário de
  `PomodoroSessionWindow.xaml:24,40,93` e `FileOrbitWindow.xaml:36,51`, que já têm.
- **Impacto:** navegação por Tab vira roleta em Settings e nas janelas de tarefa/agenda.
- **Correção:** copiar o padrão de `PomodoroSessionWindow` para esses estilos.
- **Esforço:** M

## 16. Primitivas de botão da ilha sem teclado, sem hover e com disabled mentiroso `[ui]`

- **Onde:** `Widgets/ShelfButton.cs:20` (`: Border`), `:58` (`Cursor=Hand` incondicional), `:92`
  (disabled só reduz opacidade); `Controls/IconButton.cs:93-109` e `Styles/Controls.xaml:37-38`
  (`Focusable=False`, `Cursor=Hand`, só gatilho `IsOutline`).
- **Problema:** os dois controles usados em quase toda a shelf/mídia não são invocáveis por
  teclado nem por UIA (`AutomationProperties.Name` existe, mas sem `InvokePattern`), não sinalizam
  hover e mentem o cursor quando desabilitados.
- **Correção:** `Focusable` + Enter/Espaço, `AutomationPeer` com `InvokePattern`, realce em
  `IsMouseOver`, cursor padrão + dim quando disabled. A janela não-ativável continua decisão de
  produto; `Invoke` via UIA não depende dela.
- **Esforço:** M

## 17. "Reduzir animações" ignora a preferência de animação do Windows `[ui]`

- **Onde:** `Shell/IslandWindow.xaml.cs:196` (`_transitions.ReduceAnimations = settings.ReduceAnimations`,
  só o toggle do app); `ShelfView.xaml.cs:94`, `TimerWidget.xaml.cs:93`, `CaptureWidget.xaml.cs:101`
  idem; `WindowMorph` (400 ms, `WindowMorph.cs:47-53`) recebe só a setting via
  `ServiceRegistration.cs:134,151`. Já fazem certo: `IslandViewModel.cs:283` e
  `ProgressPresenter.cs:87` (`|| !SystemParameters.ClientAreaAnimation`).
- **Problema:** quem desliga "Efeitos de animação" no Windows continua recebendo molas, morph e
  pulsações.
- **Correção:** centralizar `EffectiveReduceMotion = settings.ReduceAnimations ||
  !SystemParameters.ClientAreaAnimation`, assinar `SystemParameters.StaticPropertyChanged` uma vez
  (precedente em `IslandViewModel.cs:102,296`) e alimentar as três superfícies por esse valor único.
- **Esforço:** M

## 18. Janelas ancoradas no monitor primário e monitor persistido por índice `[ui]` + `[win]` · **fundido**

- **Onde:** `Shell/WindowPlacement.cs:31` (`WorkArea => SystemParameters.WorkArea`, só o primário),
  usada por `QuickNotesWindow.xaml.cs:69-75` e `QuickCaptureWindow.xaml.cs:105-119`;
  `SettingsViewModel.cs:161` persiste `MonitorIndex`; `MonitorService.cs:7-11` (`MonitorInfo` sem
  identidade de dispositivo); fallback silencioso em `IslandPlacement.cs:18-22` e
  `SettingsViewModel.cs:515,526`; `NativeMethods.cs:42-50` (`MONITORINFO` sem nome).
- **Problema:** (a) com a ilha no monitor 2, as janelas que crescem do widget nascem centradas no
  monitor 1; (b) monitores gêmeos aparecem como "Monitor 2/3 - 2560x1440" e, após replug/driver, o
  índice salvo aponta para outro painel físico — a ilha "muda de tela" sozinha.
- **Correção:** calcular a work area do monitor de origem (retângulo já em
  `MonitorInfo.WorkX/Y/Width/Height`) para clamp/centralização; usar `MONITORINFOEX`/nome amigável
  na lista e persistir device path/EDID em vez do índice, migrando o valor atual; avisar quando o
  monitor salvo não existir.
- **Esforço:** M

## 19. Causa raiz da instabilidade do teste de clipboard `[qa]`

- **Onde:** `tests/Island.Windows.Tests/WindowsClipboardServiceTests.cs:88,90,98-108`;
  `src/Island.Windows/Clipboard/WindowsClipboardService.cs:178,185-186,208-212`;
  `tests/Island.Windows.Tests/ClipboardCollection.cs:3`.
- **Problema:** a asserção negativa usa `Sleep(600)`, mas o serviço amostra a sequência **atual** no
  despacho (`:178`, ignora o `wParam`) e `WM_CLIPBOARDUPDATE` é latest-wins: 600 ms não provam que
  a sequência do segredo foi processada. Se a sequência muda entre `:184-186` ou o retry de abertura
  esgota em 5×20 ms, o controle de 1,5 s falha sem retry — e qualquer processo da sessão mexe na
  sequência global (a collection só serializa esta assembly). Se o clipboard não abre, o teste
  retorna verde (`:88`).
- **Conclusão:** a lógica do produto provavelmente está certa — o teste é que é insound. O teste do
  worker (`:132-148`) já prova o marcador por sequência de forma determinística.
- **Correção:** reescrever como `ExcludedFormat_IsIgnored_WhenItsSequenceIsProcessed`, usando o
  `capture` injetável do ctor (`:52-56`) com `TaskCompletionSource` gated pela sequência do
  segredo — sem `Sleep` e sem verde falso quando o clipboard não abre.
- **Esforço:** P

## 20. `JsonAngryResumeStore.Take` restaura sessão sem validar e apaga em clock skew `[qa]`

- **Onde:** `src/Island.Windows/Pomodoro/JsonAngryResumeStore.cs:35-55` (só confere `SavedAt`,
  não chama `IsConsistent`), `finally { Discard(); }`; contraste `AngryLiveState.cs:112-117,135-149`.
- **Problema:** (a) arquivo parseável mas inconsistente (`Remaining` negativo, `PlanCycle >
  PlanTotal`) volta e `RestoreSession` (`AngryPomodoro.cs:187-190`) trava os controles num plano
  impossível; (b) relógio para trás entre save e restart → `age < 0` → descarta **e deleta** a
  sessão Angry em silêncio (falha aberta).
- **Correção:** chamar `IsConsistent` no `Take`; definir e testar o contrato para `SavedAt` no
  futuro (restaurar, nunca deletar às cegas).
- **Esforço:** P

## 21. `Changed` que lança vira "erro ao salvar" depois de a nota já estar salva `[qa]`

- **Onde:** `src/Island.Core/Notes/QuickNotesService.cs:254` (persiste em `:244-246` e só depois
  invoca `Changed` sem proteção); `ViewModels/QuickNotesViewModel.cs:560-588` (captura
  `Exception` genérica e marca `SaveState.Error`).
- **Problema:** o assinante atual (`QuickNotesWidget.OnNotesChanged`) lança uma vez → usuário vê
  "tentar salvar de novo" com a nota salva; `RetrySave` regrava e lança de novo, em loop; os
  assinantes seguintes ao que lançou nunca são chamados.
- **Precedente correto:** `PerformanceMonitor.cs:187-195` (`Notify` com catch) e teste em
  `PerformanceMonitorTests.cs:136`. `QuickNotesServiceTests` não assina `Changed` nenhuma vez.
- **Correção:** `try/catch` por assinante + teste `ThrowingChangedSubscriber_DoesNotFailASuccessfulSave`.
- **Esforço:** P

## 22. `AngryLiveStateWriter` sem teste e flush concorrente permite snapshot antigo vencer `[qa]`

- **Onde:** `src/Island.Windows/Pomodoro/AngryLiveStateWriter.cs:74-83,124-136,176-189` (classe de
  190 linhas, zero referências nos testes); `AngryLiveStateStore.cs:41-54` (sem lock);
  `AtomicJsonFile.cs:68`.
- **Problema:** `Flush()` captura o estado, escreve sem gate e só depois monta a assinatura — que
  pode registrar estado mais **novo** que o arquivo gravado.
- **Cenário que quebra:** flush captura "ativo + EndUtc futuro" e trava no IO; a sessão termina e
  outro flush grava `Inactive`; o primeiro resume e sobrescreve com `Active` → o Guardian mantém
  sites minimizados depois do fim legítimo do Angry.
- **Correção:** serializar flush com gate/cancelamento e calcular a assinatura a partir do snapshot
  efetivamente gravado.
- **Teste que falta:** `ConcurrentFlush_OlderSnapshotCannotOverwriteNewer` (usa o `clock` injetável
  de `:44`).
- **Esforço:** M

## 23. `robocopy /E` no update deixa binários órfãos na instalação `[win]`

- **Onde:** `src/Island.Windows/Updates/UpdateRules.cs:145,156,159` (backup e rollback usam `/MIR`;
  a aplicação usa `/E`).
- **Problema:** binário renomeado/removido entre versões permanece na pasta de instalação, onde a
  ordem de busca de DLL do app directory dá precedência a ele.
- **Cenário que quebra:** release remove uma DLL nativa antiga → o órfão continua lá e pode ser
  carregado, ressuscitando comportamento da versão velha com o update "confirmado".
- **Correção:** `/MIR` no forward (o backup espelho já garante rollback), com teste de arquivo
  removido; exclusões explícitas só se houver arquivo de usuário na pasta.
- **Esforço:** P

---

# P2 — vale agendar

## Arquitetura e build

- **24. Stores que apagam dado em vez de preservar** `[arch]` — `JsonPerformanceSettingsStore.cs:33-39`
  (qualquer `IOException`/`JsonException` vira `Default` e o próximo `Save` sobrescreve) e
  `JsonAngryResumeStore.cs:46-54` (corrompido → `finally { Discard(); }` sem `.bad`). Divergem dos
  irmãos `JsonBudgetStore.cs:39-49` e `JsonFocusTaskStore.cs:56-62`. Correção: quarentenar em
  `JsonException` e bloquear o `Save` após falha de IO. **P.**
- **25. `BudgetBook` expõe a lista viva como se fosse snapshot** `[arch]` —
  `src/Island.Core/Budgets/BudgetBook.cs:32` (`=> _budgets`). Cast para `List<Budget>` muta o
  domínio sem `Commit()`/`Changed`; vizinhos copiam (`PomodoroSchedule.cs:86`,
  `QuickNotesService.cs:70`). Correção: `_budgets.ToArray()`. **P.**
- **26. Pureza do Core é só convenção** `[arch]` — `Island.Core.csproj:8` referencia
  `System.Security.Cryptography.Pkcs` sem usar (pacote morto); nenhum teste impede
  `PresentationFramework`/`WinForms` no Core. Correção: remover o pacote e testar os assemblies
  referenciados. **P.**
- **27. Três abstrações de relógio no Core** `[arch]` — `TimeProvider`
  (`Notes/QuickNotesService.cs:12-15`), `Func<DateTimeOffset>` (`PomodoroSchedule.cs:58-64`),
  `Func<DateTime>` (`BudgetBook.cs:13,20`, `PomodoroWeeklySchedule.cs:63-69`) e leitura direta
  (`Clipboard/ClipboardItem.cs:9-11`). `BudgetBook` usa hora local para a virada das 4h. Correção:
  migrar para `TimeProvider` mantendo overloads. **M.**
- **28. `Island.Windows.Tests` é o projeto de testes do App** `[arch]` — `Island.Windows.Tests.csproj:13-14`
  referencia `Island.Windows` **e** `Island.App`; ~36 arquivos usam `using Island.App`; existe
  `InternalsVisibleTo` só por isso (`src/Island.App/InternalsVisibleTo.cs:3`). Correção: criar
  `tests/Island.App.Tests`. **M.**
- **29. Build sem gate** `[arch]` — `Directory.Build.props:1-8` sem `TreatWarningsAsErrors`/analyzers;
  `.editorconfig` só estilo; `global.json:1` com `rollForward: latestFeature`; o trio
  Test.Sdk/xunit/runner duplicado em três `.csproj` sem `Directory.Packages.props`. Correção:
  zerar warnings, ligar o gate em Release, centralizar versões e fixar o SDK. **M.**

## Performance

- **30. GPU: ~840 strings + regex + dicionários por amostra de 1 s** `[perf]` —
  `PdhWildcardCounter.cs:59,75` (`AllocHGlobal` + `PtrToStringUni` por instância),
  `CounterGpuReader.cs:36` (duas coletas por amostra), `GpuEngineUsage.cs:24,27` (regex +
  dicionário). Correção: ler o nome como span e extrair `phys_`/`engtype_` por sufixo, ou cachear
  `instance → (adapter, engine)` e reutilizar o buffer. **M.**
- **31. Boot lê `notes.json` duas vezes** `[perf]` — `App.xaml.cs:211` (`InitializeAsync` antes do
  `Show()`, `:263`); `JsonQuickNotesStore.cs:51` (`JsonDocument.ParseAsync` só para ler
  `schemaVersion`), `:57-58` (deserializa de novo, embora `SchemaVersion` exista em `NotesFile:156`).
  Correção: deserializar uma vez e mover a inicialização para depois do `Show()`; o widget já reage
  a `Changed`. **P.**
- **32. `MotionPump` aloca array por frame e o equalizer nunca deixa o pump assentar** `[perf]` —
  `Animations/MotionPump.cs:46` (`Clients.ToArray()` por frame), `EqualizerGlyph.cs:101`,
  `MediaPreviewView.xaml.cs:29`, `IslandTransitions.cs:205` (`ApplyShape` incondicional). 60
  alocações/s enquanto toca com shelf aberto. Correção: iterar sem `ToArray()`, limitar o equalizer
  a ~30 Hz e só chamar `ApplyShape` quando alguma mola não assentou. **P.**
- **33. FileOrbit: rotação `Forever` + `DropShadowEffect` novo por hover, em renderização por software**
  `[perf]` — `FileOrbitWindow.Motion.cs:201` (rotação de 50 s eterna), `:220` (sombra criada a cada
  hover), `App.xaml.cs:188` (`SoftwareOnly`). Correção: timer de ~100 ms para a decoração e sombra
  única congelada ou `BitmapCache`. **P.**
- **34. Blur de até 350k px por troca de modo, na CPU** `[perf]` — `IslandTransitions.cs:59,377,379`
  (fases 100 ms + 160 ms) com `ProcessRenderMode = SoftwareOnly` (`App.xaml.cs:188`). Correção:
  desligar/reduzir o blur nas camadas grandes (Expanded/Clipboard), mantendo opacity+scale. **P.**
- **35. Sessão Angry: flush de 5 s + guardian reparseando a cada 2 s** `[perf]` —
  `AngryLiveStateWriter.cs:18,162`, `GuardianHost.cs:83,138`, `GuardianPolicy.cs:14`,
  `AngryLiveStateStore.cs:64`. Correção: guardian faz `stat` e só parseia quando muda; escritor
  sobe para 15 s (o guardian extrapola pelo timestamp do snapshot). **P.**
- **36. Thumbnail de mídia sem teto e com cópia dupla** `[perf]` — `WindowsMediaService.cs:287-288`
  (`CopyToAsync` sem limite + `ToArray()`), array retido em `_thumbnail` e
  `IslandViewModel._lastArtworkBytes`; `DecodePixelWidth = 160` (`IslandViewModel.cs:402`) só limita
  o decode. Correção: teto de ~2 MB contando bytes e reutilizar o buffer. **P.**
- **37. "Copiar imagem" faz IO + decode/encode BMP síncronos na UI** `[perf]` —
  `CaptureWidget.xaml.cs:209` (`File.ReadAllBytes`), `ClipboardView.xaml.cs:177`
  (`ClipboardImageCodec.ToBmp`), `ClipboardImageCodec.cs:47` (decode sem `DecodePixelWidth`).
  Correção: worker STA + botão desabilitado durante a cópia. **M.**
- **38. `TimerRing` aloca geometria por frame** `[perf]` — `TimerRing.cs:107,121`
  (`new PathFigure`/`ArcSegment`/`PathGeometry` por redraw), `TimerWidget.xaml.cs:23,166` (20 Hz
  rodando, 60 Hz no glide). Correção: mutar a mesma figura/arco. **P.**

## Windows e integração

- **39. Ilha aparece em toda captura de tela** `[win]` — nenhum uso de `SetWindowDisplayAffinity` em
  `src/`; `OverlayWindowService.cs:15-26` só cuida de ex-style/topmost e `DibFrame.cs:58-67` usa
  `CAPTUREBLT`. Correção: `WDA_EXCLUDEFROMCAPTURE` (0x11) em `ApplyOverlayStyles`, fallback
  `WDA_MONITOR`; validar o `ScreenGrabber` interno. **P.**
- **40. `EscapeKeyWatcher` engole Esc globalmente com a transição invisível** `[win]` —
  `PomodoroTransitionWindow.xaml.cs:131-140,158-159` instala hook LL armado; o próprio comentário
  admite janela sem foco/visível. Cenário: jogo fullscreen na frente por até 25 s → Esc do menu de
  pausa é engolido. Correção: predicado `GetForegroundWindow() == hwnd`/`IsActive`. **P.**
- **41. Janela de retry do `OpenClipboard` é de ~80 ms** `[win]` — `WindowsClipboardService.cs:21-22`,
  `:205-235`, `:378-386` (5×20 ms; falha devolve `null` na hora) e `ClipboardReader.cs:39-61`
  marca `_failedSequence` sem reler. Cenário: seleção grande no Word/Excel com clipboard ocupado
  >80 ms → a cópia nunca entra no histórico. Correção: reenfileirar com backoff até ~2 s num
  worker, conferindo `GetClipboardSequenceNumber()`. **M.**
- **42. Autostart nunca reconciliado** `[win]` — `ServiceRegistration.cs:80-87` (`Set` só roda quando o
  toggle muda), `OverlayWindowService.cs:43-72` (`IsEnabled()` sem chamadores). Cenário: chave Run
  apagada no msconfig, ou pasta de instalação movida → o app nunca sobe e a UI mostra "ligado".
  Correção: na subida, comparar a chave com `ProcessPath` e reaplicar. **P.**
- **43. Saída de fullscreen/display change não reavaliam o estado nem reaplicam topmost** `[win]` —
  `IslandWindow.xaml.cs:431-433` (unsuspend sem `KeepOnTop`), `App.xaml.cs:1110`
  (`OnDisplayChanged` só faz `Nudge`), `IDisplayService.cs:6-10` sem `Evaluate` (embora
  `FullscreenDetector.cs:75` o tenha). Cenário: trocar resolução com jogo fullscreen →
  `_isFullscreen` fica preso. Correção: expor `Evaluate()` na interface e chamar com debounce em
  display-change/resume/unlock; `KeepOnTop` no unsuspend. **P.**
- **44. Janelas abertas pela ilha dependem só de `Activate()`** `[win]` — `IslandWindow.xaml:11-15`
  (`ShowActivated=False`), `QuickNotesWindow.xaml.cs:77-80`, `SettingsWindow.xaml.cs:54-68`; nenhum
  `SetForegroundWindow`/`AllowSetForegroundWindow` em `Island.App`. Cenário: Chrome em foreground →
  a janela abre atrás e só pisca na taskbar. Correção: helper único de ativação
  (`AttachThreadInput`+`SetForegroundWindow` ou topmost temporário). **M.**
- **45. Download e extração do update sem teto** `[win]` — `GitHubUpdateService.cs:196-229,280-288`
  (sem limite de bytes), `UpdateRules.cs:69-75` (`ZipFile.ExtractToDirectory` sem limite de
  entradas/total), releases sem `digest` aceitas sem SHA-256. Cenário: asset corrompido/gigante
  (zip-bomb) enche o volume durante o update. Correção: teto de bytes no download e na extração,
  com contagem por entry e rejeição de caminho absoluto/reparse. **M.**

## UI, conteúdo e consistência

- **46. Quatro botões do `MediaControls` fingem funcionar** `[ui]` — `MediaControls.xaml:16-25,44-53`
  (Shuffle/Star/Repeat/Device com `Decorative (no command yet)`), mas herdam `Cursor=Hand`
  (`Styles/Controls.xaml:38`) e escala de pressão (`Controls/IconButton.cs:93-109`); os transportes
  (`:27-42`) não têm `ToolTip` nem `AutomationProperties.Name`. Correção: desabilitar de verdade ou
  remover; nomear os transportes. **P.**
- **47. Truncamento sem tooltip** `[ui]` — `QuickNotesWindow.xaml:541,546,550`, `NoticeView.xaml:28-36`
  (agravado pelo auto-dismiss de ~3 s), `ShelfButton.cs:75` (`NoWrap` sem `TextTrimming`, o rótulo
  vaza do fundo). Correção: `ToolTip` com o texto completo (precedente
  `WeeklyPomodoroScheduleWindow.xaml:183`) e `TextTrimming` no `ShelfButton`. **P.**
- **48. Exceção crua do SO na UI** `[ui]` — `FileOrbitWindow.xaml.cs:271-272` (`InputPreview.Text =
  ex.Message`), `:332-333`, `:349`, embora o mesmo arquivo saiba fazer certo em `:289,295,308`.
  Correção: mapear para mensagens pt-BR orientadas a ação, com detalhe técnico só no log. **P.**
- **49. Sem tokens de design; cada janela inventa paleta, fonte e raio** `[ui]` — paletas inline em
  `PomodoroSessionWindow.xaml:6,14,24,40`, `QuickNotesWindow.xaml:34-42,106,124-125`,
  `FileOrbitWindow.xaml:97,159`; raios de casca 12/16/18/20/32 sem escala; cada janela declara
  fonte própria (`SettingsWindow.xaml:12`, `FileOrbitWindow.xaml:6` Sora, `BudgetEditor.xaml:12`);
  e `docs/design-system.md` só tem o título. Correção: promover tokens semânticos
  (surface/raised/border/text/muted/error/accent, escala de raio, papéis tipográficos) e migrar
  incrementalmente. **G.**
- **50. `UseLayoutRounding` ausente justamente na ilha** `[ui]` — ausente em
  `IslandWindow.xaml:1-16`/`ShelfView.xaml:1-5`; presente em `QuickNotesWindow.xaml:24`,
  `SettingsWindow.xaml:15`, `BudgetWindow.xaml:12`. Cenário: 125%/150% borra bordas de 1 DIP e
  texto miúdo da ilha. Correção: `UseLayoutRounding="True"` na raiz da ilha e das Views, validando
  a 125%/150%. **P.**

## Testes e robustez

- **51. `PomodoroTimer.Restore` aceita estado impossível e perde o "já avisei"** `[qa]` —
  `PomodoroTimer.cs:289-320,310,715-720` copia tudo sem validar (o `IsConsistent` vive em
  `Island.Windows`, camada que o Core não referencia) e zera `_prepareNotified`, que nem existe em
  `PomodoroTimerState` (`PomodoroResumeState.cs:7-22`). Efeito: Play após restart repete o aviso
  de fim de foco; `Remaining` negativo completa a fase na hora. Correção: validar/normalizar no
  Core e persistir o "já avisei". **P.**
- **52. `JsonQuickNotesStore`: BOM/arquivo vazio sem teste** `[qa]` — `JsonQuickNotesStore.cs:51-74`
  trata qualquer `JsonException` movendo o arquivo inteiro para `.bad` e devolvendo coleção vazia.
  Não há teste com BOM UTF-8/UTF-16 nem 0 bytes: um editor que salva com BOM faz a base "sumir" em
  silêncio. Bônus: `JsonQuickNotesStoreTests.cs:86,118` afirma ausência de `notes.json.tmp`, mas o
  temporário real é `notes.json.<guid>.tmp` (`AtomicJsonFile.cs:11`) — a asserção passa sempre,
  mesmo com órfãos. **P.**
- **53. Testes com relógio real e margens curtas** `[qa]` — `QuickNotesViewModelTests.cs:57-65`
  (debounce de 20 ms + `Task.Delay(100)` sobre `TimeProvider.System`),
  `PomodoroTransitionWindowTests.cs:69-83` (6 s reais por caso, janela 5,8–9 s),
  `ReducerAndSchedulerTests.cs:176-187` (prova ausência com `Sleep(300)`, falso-verde se o callback
  atrasar). Correção: `TimeProvider` manual (o VM já aceita o parâmetro em `QuickNotesViewModel.cs:86`)
  e sinal de expiração em vez de sono. **P.**
- **54. `WindowsDeviceNoticeSource` (345 linhas) sem testes e sem seam** `[qa]` —
  `src/Island.Windows/Devices/WindowsDeviceNoticeSource.cs:34-47,52-92,126-152,205-228,261-279`.
  Factories de `DeviceWatcher` hardcoded: baseline (USB=1, Bluetooth=2), falha de factory/`Start`,
  `catch` que engole update malformado (`:151`) e drain pós-`Dispose` (`:225` fora do lock) nunca
  são exercitados. Correção: extrair o mapeamento props→endpoint e o baseline para seams. **G.**
- **55. `GuardianTitleGuard`: falha parcial de hook nunca é retentada** `[qa]` —
  `GuardianTitleGuard.cs:95-106` (`InstallHooks` mantém o primeiro hook e retorna `false`),
  `:97` (a guarda declara sucesso sem instalar o que falta), `:68-78` (`SetMode` só loga e segue).
  Efeito: Guardian roda para sempre sem `EVENT_OBJECT_NAMECHANGE` — troca de aba para site
  bloqueado não minimiza, só com um warning no log. **G.**
- **56. `WindowsKeyboardHook`: timeout no `Start` instala hook na thread condenada** `[qa]` —
  `WindowsKeyboardHook.cs:54-69,73-98,144-176`; `MessageWindowThread.cs:95-112` admite que o item
  enfileirado roda depois do dispose. Efeito: aviso de Caps Lock morre em silêncio para o resto do
  processo, com hook LL vazado; o `Start` seguinte retorna `true` sem instalar (`:75`). **G.**

---

# Ordem sugerida

1. **P0-1 + P0-2** (teste de DI com factories; `try/catch` no `RaiseChanged`). São os dois únicos
   caminhos que ainda produzem release quebrada ou processo morto.
2. **#3 + #4** (gate de testes e retomada no release; `Trace` → Serilog). Baratos e mudam o custo
   de diagnóstico de todos os outros itens.
3. **#5 + #7 + #8 + #9** (fechamento das notas, watchdog de 10 s, checkpoint de 5 s, peak de 25 Hz).
   Quatro correções pequenas que tiram CPU/IO contínuo e travamentos do caminho mais usado.
4. **#10 + #11 + #12** (`GetWindowText`, gravação em sessão bloqueada, COM de desktops virtuais).
   Congelamentos e vazamentos que aparecem em uso real, difíceis de reproduzir depois.
5. **#13–#19** (contraste, i18n, foco, teclado/UIA, reduce motion, multi-monitor, teste de
   clipboard). Acabamento com evidência pronta; o #19 elimina o flaky conhecido.
6. **#20–#23** e depois os P2 por domínio.

## Cobertura e limites

- Auditoria estática por leitura de código. Nada foi buildado, testado ou executado.
- Não houve verificação em runtime: contraste medido por cálculo WCAG sobre os tokens, custos de
  performance estimados por ordem de grandeza, corridas inferidas por leitura.
- `src/SysGuard` foi coberto apenas onde cruza com o App (`SysGuardHost`); o Connect em si já está
  mapeado nos itens 12–14 da auditoria de 11/12.
- Nenhum arquivo de produção foi alterado por esta auditoria.
