# Plano de Refatoração Ultra Segura — Dynamic Island

**Data:** 21/12/2026  
**Baseline:** v0.4.77, commit `79003fb` (`main` limpa)  
**Escopo:** refatorações estruturais e mecânicas **sem mudança de comportamento observável** e sem novas features.  
**Método:** diagnóstico consolidado com 3 explorers, `qa-testes` e `oracle` (modelo `deepseek-v4.1-flash-1214#max`), mais inspeção dirigida do código atual. Os relatórios de auditoria antigos (`docs/auditoria-refatoracao-2026-12-11.md` e `docs/achados-melhoria-2026-12-15.md`) estão defasados em vários pontos; este plano parte do estado real da v0.4.77.

---

## 0. Regras de ouro

1. **Zero mudança de comportamento no mesmo lote.** Correção de bug, feature nova, migração de dados, tradução, mudança de timer/intervalo ou de texto de UI vão em lotes e releases separados.
2. **Contratos externos são congelados:** formatos JSON em disco, nomes de campos, `schemaVersion`, chaves/tópicos de telefone, protocolos de pipe/FCM/Connect, texto/ordem do script de update, caminhos de instalação, textos de log usados em diagnóstico e atalhos globais.
3. **Um lote = um objetivo = um PR/merge pequeno** (orçamento alvo: ≤ ~300–400 linhas alteradas; 1 módulo + testes). Se estourar, dividir antes de começar.
4. **Testes de caracterização primeiro.** Onde o comportamento atual tem idiossincrasias, congelar o observável (incluindo textos, ordem de chamadas, JSON literal e bytes) antes de mover código. Não “melhorar” a asserção existente para acomodar o refactor.
5. **Sem feature flags de produto para refatoração.** Usar apenas seams de teste/DI já existentes (`InternalsVisibleTo`, fakes de `Island.Core/Fakes`, injeção por construtor).
6. **Não misturar com o ROADMAP de features.** Refatoração não adiciona `Port Radar`, OCR, sync, etc.; apenas prepara terreno e reduz risco.
7. **Trabalhar em worktree descartável por lote a partir da `main` limpa.** Integrar na `main` só com gates verdes; nunca publicar direto de worktree; um lote por vez na `main`.
8. **Reverter é normal.** Se um lote falhar num gate ou exigir decidir comportamento, `git revert` e replanejar em fatias menores — não “consertar no meio”.

---

## 1. Linha de base e gates

### 1.1 Baseline atual (v0.4.77)

- Solução: `DynamicIsland.slnx` (Core, Windows, SysGuard, App, Core.Tests, Windows.Tests, SysGuard.Tests).
- Suítes: **1.314** testes Core, **620** Windows, **798** SysGuard (~2.732 no total). Um teste de clipboard real é instável e o `release.ps1` o roda à parte com até 3 tentativas (`WindowsClipboardServiceTests.ExcludedFormat_IsIgnored_WhileNormalCopyIsCaptured`).
- Build: compila; há warnings conhecidos — CS0108 em `QuickCaptureWindow` (`Margin` e `Content` ocultam membros base) e centenas em `tools/SysGuard.Tests` (`xUnit1031`, `CS8602`). Não introduzir warnings novos.
- `release.ps1` já roda as três suítes, `--smoke-test` do build publicado, gera zip, commit de versão, tag, push e `gh release create`.
- Estado do SysGuard: **atenção — ver §2.2 (bloqueador P0)**.

### 1.2 Gate comum — obrigatório em todo lote

1. `git status` limpo; branch/worktree criada de `main` no tag `v0.4.77` (ou no commit atual aprovado).
2. `dotnet test DynamicIsland.slnx` verde nas três suítes (mesmo filtro de flaky do `release.ps1`; depois o teste flaky isolado passa em até 3 tentativas). Sem skip novo; contagem de testes ≥ baseline.
3. `dotnet publish src/Island.App/Island.App.csproj -c Release -r win-x64 --self-contained false` + `DynamicIsland.exe --smoke-test` retorna 0 em até 30 s.
4. Zero warning novo nos projetos tocados; zero `Trace` novo; zero `Dispatcher.Invoke` síncrono novo; zero espera bloqueante nova em thread de UI.
5. Diff revisável: movimentos mecânicos com `git diff --color-moved` ≥ ~95%; se o arquivo mudou de lugar/lógica, separar em commits: (a) mover idêntico, (b) seam/wiring, (c) testes.
6. Checklist manual da área tocada (ver §7). Lotes que tocam IO/timers/COM: medir antes/depois (`ResourceLeakTests`, `--soak`, uso de CPU ociosa, tempo de save).
7. Atualizar este documento marcando o lote como concluído e registrando data/commit.

### 1.3 Critérios de ABORTAR e reverter o lote

- Qualquer teste vermelho não explicado como flaky pré-existente; queda de contagem; skip novo.
- Mudança observável fora da especificação: JSON/fixture dourada alterada, bytes de protocolo, textos de UI/log, ordem de inicialização/encerramento, atalho global.
- Necessidade de alterar qualquer invariante do §3 ou tocar arquivo fora do escopo do lote.
- Smoke/shutdown/update encostar no watchdog de 5 s, travar ou gerar exceção nova; regressão visual, de clique atravessando transparência ou de não ativação.
- Validação obrigatória (VM Windows / dois PCs) indisponível para lote que a exige.
- Extração “pura” exigir mais de 2 rodadas de decisão de comportamento, ou precisar relaxar teste existente sem justificativa documentada.

---

## 2. Bloqueadores e decisões antes de começar

### 2.1 P0 de verificação (entra no Lote 0)

- `ServiceRegistrationTests` só usa `ValidateOnBuild`, que **não executa** `GetRequiredService` dentro de lambdas factory (`ServiceRegistration.cs:119-363`). O bug da v0.4.12 continua possível em serviços resolvidos sob demanda.
- Ação: teste que resolve as factories de forma segura (ver Lote 0), sem ligar `ValidateOnBuild` no `Build()` de produção.

### 2.2 P0 de contrato do SysGuard (decisão de produto antes de refatorar)

- `src/SysGuard/Service/ServiceHost.cs:80-95` **não sobe mais o `PipeServer`** — só remove travas legadas e aguarda stop.
- Porém `ServiceInstaller.cs:125-131,789-821` ainda exige `PING=OK` e `STATUS=OK PROTECTED`; `SysGuardHost` (menu de proteção/reparo/senha/desinstalação) e `SysGuardEntry --status/--uninstall` ainda consultam o pipe; promoção a protegido nunca mais responde.
- Consequência: reparo/instalação tendem a estourar timeout e fazer rollback; menu mostra ações que não funcionam. **Não refatorar o SysGuard em cima desse estado.**
- Decisão necessária (fora do refactor, com aprovação explícita): **(a)** manter o bloqueio aposentado e subir um responder mínimo de pipe (`PING`, `STATUS` → `OK UNPROTECTED`, `VERSION`, `ERR` para o resto) ajustando `WaitForHealthy`; **ou (b)** retirar de vez menu/CLI/gate de prontidão do instalador. Qualquer opção: teste de contrato do host + smoke de instalação em VM Windows antes de seguir para o Lote 9.

### 2.3 Defeitos encontrados no diagnóstico (NÃO corrigir dentro de refactor)

Registrar e tratar em lotes de correção separados, com teste que reproduz primeiro:

- `MentalBridgeServer` travessia de caminho no estático (`StartsWith(fullRoot)` sem separador) e `Start` com catch estreito que pode deixar `_gate` preso; CORS amplo (`null`, qualquer extensão/localhost) em rotas POST.
- `AngryLiveStateWriter.Flush` sem serialização (escritas concorrentes podem finalizar fora de ordem) — e `AngryLiveState` duplicado entre Island.Windows e SysGuard.
- `PersistentPeerLink.Dispose` pode liberar semáforo ainda usado por loop/heartbeat.
- `PhoneTokenSyncListener`/FCM: campos sem lock (`_firstConnect`, `_accessToken` no 401).
- `FileActionService`: publicação de staging move arquivo a arquivo sem rollback/cancelamento entre movimentos.
- `JsonQuickNotesStore`/`JsonCalendarStore`: exceções de IO não tratadas em alguns caminhos; `IslandSettings` NRE com listas nulas.
- `SysGuardHost` métodos mortos (`76-200`) e README/`verify-install.ps1`/`reset-sysguard.bat` de era legada.

---

## 3. Invariantes congelados (contratos que não podem mudar)

### 3.1 Entrada, janela e encerramento
- Ordem em `OnStartup`: `ClipboardReader.RunIfRequested` → `GuardianHost` → `SysGuardEntry.HasMode` → `base.OnStartup` → `StartAsync` em try/catch → falha: log + `MessageBox` (exceto `--smoke-test`) + `ShutdownIsland(1)`.
- `--smoke-test` não pega mutex, não confirma handshake, não cria live state/guardian, sai 0 (~3,5 s) ou 1 na primeira exceção. `--demo`/`--soak` nunca tocam update handshake.
- `ProcessRenderMode = SoftwareOnly` antes da primeira janela; Serilog + `SerilogTraceListener` antes do DI; `Show()` antes de mídia/coordinator; `coordinator.Start()` antes das fontes de aviso.
- `IslandWindow`: canvas 1120×330; `WM_MOUSEACTIVATE` → `MA_NOACTIVATE`; recusa `Close()`, `WM_CLOSE`, `SC_CLOSE` até `_allowClose`; `WM_ENDSESSION` com `wParam != 0` libera; `TaskbarCreated` reafirma overlay e atualiza tray; `Nudge`/surface refresh 1,5 s e 6 s; hit-test só na forma.
- `OnExit`: `Mouse.Capture(null)` e watchdog de 5 s **primeiro**; depois unsubscribe clipboard, fontes, `SystemEvents`, timers, disposals na ordem atual, fechar janelas, `_services.Dispose()`, `_guard.Dispose()`, `Log.CloseAndFlush()`, `base.OnExit`. Nada pode escapar do `OnExit`; sem `await` depois de `ShutdownIsland()`.

### 3.2 Update e handoff
- `InstallUpdateAsync`: trava `_quitRequestInProgress`; antes do launch: desabilita edição de notas, flush de notas (falha aborta), prepara gravação, `PrepareForUpdate` (StopGuardian → Flush live → salva resume Angry ou exige frase); `ShutdownIsland()` só depois de `InstallAsync` verdadeiro; `finally` restaura editing/guardian/notas em falha.
- Script de update: parar instâncias → backup `/MIR` em `DynamicIsland.previous` → cópia `/MIR /XD tools` → abrir → esperar até 120 s por `update-state/confirmed.txt` → rollback + `result.txt` em falha. `ConfirmStartup` é o último passo real e não roda em demo/soak/smoke. Nomes de arquivos, caminhos e ordem das linhas do script são contrato entre versões.

### 3.3 Settings
- `Apply`: aplica em memória imediatamente; persiste; `Applied` após cada chamada; `Saved` **só** em gravação bem-sucedida; `SaveFailed` uma vez por sequência de falhas; RunKey só muda quando `StartWithWindows` muda; `SettingsTamperWatch` depende de `Saved`/`NoteApplicationSave`.
- `IslandSettings`: JSON camelCase, defaults, tolerância a campos ausentes/desconhecidos, `Equals`/hash por valor incluindo coleções (ordem sensível), `Sanitize` idempotente; token FCM protegido por DPAPI no disco.

### 3.4 Pomodoro / Angry / Foco
- `PomodoroTimer`: relógio monotônico (`TickCount64`), `Remaining` derivado e não acumulado, geração invalida tick atrasado, ordem `Changed` → `PhaseCompleted` → `Transitioned`, assinantes isolados, pós-`Dispose` silencioso, `ControlsLocked`/`PlanChangesLocked`, `Restore` não mexe em `ControlsLocked`. Não trocar por `PeriodicTimer`/`DispatcherTimer`.
- Semanal: só encerra sessão que iniciou (`_ownsSession`), grade `AlignToBlock`, tolerância <1 s, pulo de um dia/prompt, `reconcileOnCreate: false` + `RefreshNow` explícito em `TimeChanged`/Resume.
- Continuidade: checkpoint ~5 s só rodando; pausa por inatividade 1..120 min; lock/suspensão pausa foco normal e não Angry; restore sempre pausado; arquivo ilegível nunca sobrescrito.
- Angry: sessão cobre o plano todo; `Locked` só em foco; regras de frase longa, celular, desktop lock (ReturnDelay 2 s, SamplePeriod 500 ms, geração invalida callbacks); `AngryLiveState` JSON plano em ms exatos (campos `version`, `savedAtUtc/savedAtMs`, `active`, `locked`, `scheduled`, `phoneBlockEnabled`, `breakReleaseOpen`, `phrase`, `endUtc/endMs`, `timer{...}`), `endMs` autoridade, restauração máx. 10 min.

### 3.5 Estante e janelas
- Linhas normalizadas por `IslandShapeTable.FitRows`, nunca vazias; página válida por `ShelfLayout.ValidPage`; `DragThreshold=5`, zonas `RowAboveY=12`, `RowZoneBottom=ShelfHeight+40`; durações de slide 120/180 ms; commit usa `Resolve(row).Select(Id)`; `LayoutChanged`/`DragActiveChanged` nos mesmos momentos; `_savedRows` nunca vazio.
- `IslandWindow` drag/hold/throw: `HoldDuration=350ms`, `HoldSlop=4`, `ThrowBufferMs=150`, `ThrowWindowMs=120`, `ThrowMinSpanMs=30`, `ThrowSpeedDip=1000` escalado por DPI, `|vy| >= 2|vx|`, opacidade 0.85 durante drag, `CanDrag` só em Compact/Volume/MediaPreview/Notice/Mini, `SaveDragPosition` só no monitor escolhido. **Nomes privados usados por testes via reflexão não podem ser renomeados sem atualizar o teste no mesmo commit** (`_dragging`, `OnIslandMouseMove`, `OnIslandReleased`, `PomodoroContinuity._poll/OnPoll`, `FileOrbitWindow._destination`, etc.).

### 3.6 Persistência, telefone, clipboard, captura, arquivos
- Stores JSON: `notes.json` com `schemaVersion=1` e quarentena `.bad` sem sobrescrever; schema futuro propaga erro e preserva arquivo; settings ilegível bloqueia escrita até reload; contador com debounce 400 ms e flush no dispose; tarefas/orçamento/game-notes com versões/quarentena; `AtomicJsonFile` (tmp único + Flush(true) + Replace/Move) não muda nesta rodada. Não unificar políticas divergentes sem decisão explícita.
- Telefone: tópicos `di-ack-`/`di-token-` derivados de SHA-256, saltos de domínio `dynamic-island-ack-v1:`/`dynamic-island-token-v1:`, payload ack v1 tolerante a 0/1/"true", confirmação `applied && a11y`, timeout 20 s, retry 5/15/45 s, FCM data-only HIGH, limites 120 min/4 h, backoff ack ≤8 s, token sync lookback 12 h, fluxo de bloqueio de 3 min no descanso.
- Clipboard: nunca persistir nem vazar formatos privados; `ExcludeClipboardContentFromMonitorProcessing`/`CanIncludeInHistory=0`/`CanUploadToCloudClipboard=0`; supressão de escrita própria por sequência; orçamento 64 MiB; texto ≤20k chars; protocolo binário do `ClipboardReader` (tipo+seq, resposta JSON, timeout 5 s, 64 MiB).
- Captura: um único recording; timeout 5 s; Start/Stop/Handoff serializados; `RecordingEnded` idempotente; nomes `CaptureNaming`; PNG atômico; Dispose finaliza arquivo.
- Arquivos: só copia/gera (nunca altera/apaga originais); saída vazia e fora das entradas; staging `.island-work-<guid>` só publica completo; limite 20.000 arquivos; extract rejeita traversal/links/10 GB; ferramentas externas via `ArgumentList`.
- Áudio: todo COM/WASAPI na thread MTA própria (`Island.AudioMixer`, `Island.FocusSounds`); UI só lê snapshot; falha de dispositivo nunca lança; metering 40 ms só com escopo aberto; troca de dispositivo padrão → Reattach; idle zero CPU.

### 3.7 SysGuard / Connect (quando chegar a vez)
- Serviço: StartPending → Running (STOP|SHUTDOWN) → StopPending → Stopped; `WaitHint` 15 s; `TryCompletePendingDelete` antes de tudo; limpeza legada antes de Running; exceção nunca sai de `ServiceMain`.
- Instalador: rollback só desfaz se `arquivosSubstituidos`; para vigia antes do principal; `install.lock` sempre removido; RunKey aponta para a UI; `component.dat` só após principal+vigia saudáveis; reparo nunca apaga instalação saudável.
- Connect v1: `v:1`, nomes de campos JSON, `ConnectKinds`, códigos de erro, SAS sobre transcript, framing envelope big-endian 32-bit + bulk header tipo+tamanho LE / blocos 64 KiB, `_writeGate` serializa frame+bulk; nenhum payload antes de pareado; autorização rechecada em voo; `_activeInput` exclusivo com epoch e `ReleaseAll` sempre em saída; timeouts 60 s sessão sem heartbeat, 30 min transferência, 2 min imagem; `Ping` promove sessão a alvo de clipboard; `_stop` cancela tudo. Bytes/JSON são contrato com Android e outros PCs: fixtures douradas antes de qualquer codec.

---

## 4. Lotes de refatoração (ordem recomendada)

> Cada lote abaixo é independente quando indicado; os de maior risco só entram depois dos gates acumulados. “Tamanho” é estimativa de esforço (P/M/G).

### Lote 0 — Rede de segurança de verificação (testes/CI) · P · risco ~0

**Objetivo:** criar a rede que pega regressão antes de tocar produção.

- [ ] Teste que resolve os singletons registrados por factory de forma segura (substituir descritores que acessam disco/nativos/rede por fakes; `SettingsHolder` isolado em `%TEMP%`; verificar `ServiceRegistration.Build(demo:true)` resolve subconjunto seguro e todas as factories usadas por comandos/estado).
- [ ] Documentar baseline em `docs/` ou neste arquivo: contagem de testes, warnings, tempos, comandos de reprodução.
- [ ] Traits/collections para separar testes de integração/desktop/serviço/clipboard real; manter `dotnet test DynamicIsland.slnx` como gate oficial.
- [ ] Helpers determinísticos compartilhados (fake clock/scheduler existente, builders de `IslandSettings`/`IslandCoordinator`, `WaitUntil`).
- [ ] Fixtures douradas iniciais (não alterar produção): JSON literal de `IslandSettings`, `angry-live.json`, `notes.json`, `pomodoro-session.json`, schemas de agenda; hash/texto do script de update? (congelar em teste de `UpdateRules` existente).

**Aceite:** produção intocada; todos os testes verdes; factories cobertas; nenhum skip novo. **Rollback:** reverter commit de teste.

### Lote 1 — `release.ps1` em duas fases e retomável · M · risco baixo (app intocado)

**Objetivo:** fracionar empacotamento e publicação, evitando commit/tag órfãos e bump duplicado em falha parcial.

- [ ] Extrair funções/etapas: preparar (testes → bump de `Directory.Build.props` → publish → smoke → zip em staging) e publicar (commit só de `Directory.Build.props` → tag → push HEAD → push tag → `gh release create`).
- [ ] Pré-checar `git ls-remote --tags`/commit/tag/release existentes; em falha após push, imprimir/executar comando de retomada sem criar nova versão; restaurar `Directory.Build.props` em qualquer falha antes do commit.
- [ ] Testar em clone/repo git descartável com falhas injetadas antes do build, após commit local, após push de HEAD, após push de tag e após `gh release create` (fakes para `gh`/dotnet ou dry-run).
- [ ] Manter: árvore limpa obrigatória, `TEMP/TMP` em `release-out/test-temp`, smoke 30 s, commit `Release vX.Y.Z` só com a versão, ordem HEAD → tag → release, retry do teste flaky (ou mover o flaky para trait/script separado).

**Aceite:** execução normal idêntica em efeito; falhas injetadas não deixam estado ambíguo; nenhum arquivo do app alterado. **Rollback:** script é versionado; reverter e usar versão anterior.

### Lote 2 — Blindagem de eventos e locks pontuais · P · risco baixo

**Objetivo:** eliminar a classe “assinante que lança derruba callback” e pequenas corridas sem mudar o caminho feliz.

- [ ] `PomodoroWeeklySchedule`: usar `SafeEvents` em `Changed`/`ResumeConfirmationRequested`; teste com assinante que lança + pós-Dispose.
- [ ] Revisar `ConnectAgent` e `PhoneBlockFlow`/listeners para eventos em thread de fundo: handlers que lançam não podem derrubar sessão; `Unsubscribe` de lambdas no `App`/`OnExit`.
- [ ] `AngryLiveStateWriter`: serializar `Flush`/`Save` (lock + geração/ordem) mantendo JSON idêntico; teste de flush concorrente e JSON literal.
- [ ] `PhoneTokenSyncListener`/`FcmPhoneBlockNotifier`: locks em `_firstConnect`/`_accessToken`, sem alterar tempos/tópicos; testes de concorrência.
- [ ] `PersistentPeerLink.Dispose`: esperar/loop ou não descartar gate antes do loop terminar; teste dispose durante heartbeat/lease (sem mudar backoff/protocolo).

**Aceite:** testes novos de concorrência/assinante passando; todos os existentes verdes; zero mudança de JSON/tempos. **Rollback:** cada correção em commit separado.

### Lote 3 — Limpeza mecânica e constantes · P · risco baixo

- [ ] Remover código morto confirmado em `SysGuardHost` (`EnsureProtectionInstalledAsync`, `RefreshComponentIfPendingAsync`, `ServiceImageIsCurrent`) — confirmar com grep/compilação; **não** mexer em `StartAsync` (continua só InitLog + StartConnectAgent).
- [ ] Mover `SettingsHolder`/`SettingsApplier` de `ServiceRegistration.cs` para arquivos próprios, namespace igual, sem edição de lógica; adicionar teste de ordem `Applied`→`Saved`/`StartWithWindows`.
- [ ] Extrair `NoticeGlyphs` (constantes de glyph `"check"`/`"timer"`/etc.) e `AppPaths` (nomes de diretório/arquivo) substituindo literais por arquivo/commit, mantendo os valores exatos.
- [ ] Extrair `IslandShapeTable` de `IslandTransitions.cs` para arquivo próprio (texto idêntico, mesmo namespace) e adicionar testes de `FitIds`/`FitRows`/`Fits`/`RawWidth`/`ShelfWidth` antes de qualquer mudança.
- [ ] Renomear membros que ocultam `Window`/`ContentControl` em `QuickCaptureWindow` (`Margin`→`CardMargin`, `Content`→`CardContent`) ajustando XAML/testes; eliminar CS0108.
- [ ] Mover `WriteExitTrace`/`RegisterExitTrace` para `Diagnostics/ExitTrace.cs` + testes (temp dir; nunca lança; idempotência), mantendo formato da linha.
- [ ] Revisar `release.ps1`? já feito no Lote 1. Atualizar `verify-install.ps1`/`reset-sysguard.bat`/README do SysGuard apenas como decisão de docs legadas (§2.2), sem tocar comportamento.

**Aceite:** diff mecânico (`--color-moved`), zero mudança de strings/textos/chaves; build sem CS0108; suíte verde.

### Lote 4 — Extrações puras de UI/ViewModels/Janela · P/M · risco baixo–médio

Cada item é independente e pode virar um PR próprio:

- [ ] `SettingsViewModel`: extrair `SettingsNormalizer` (`Normalize`/`SnapSeconds`/`IsValidMonitor`) e `SettingsReset` (`ResetToDefaults` puro) com testes de limites, monitor inválido e lista preservada exatamente como hoje (`AuditRegressionTests`); VM só delega.
- [ ] `QuickNotesViewModel`: extrair `QuickNoteDraftMapper` (CaptureDraft/LoadNote/ClearDraft puros) + testes; **não tocar** em `QueueAutosave`/`SaveSnapshotAsync` sem characterization própria.
- [ ] `ClipboardView`: extrair `ClipboardListSync.Apply(entries, items)` puro (ordem/identidade por Guid/IsLatest) + testes; factory de entrada testável com fakes.
- [ ] `IslandShapeTable`? já no Lote 3; aqui apenas consumidores se necessário.
- [ ] Controladores de atalho: caracterizar `GameNotesHotkeyController`/`CaptureHotkeys` com fake `IGlobalHotkey`; extrair helper `HotkeyRegistration.TryCreate` migrando um controlador por commit, APIs públicas idênticas.
- [ ] `IslandWindow` (parte pura): extrair `CloseGuard` (`ShouldBlockClose(msg,wParam)`/`Allow`), `ThrowDetector`, `IslandDragRules` (`CanDrag`, `HoldsInteraction`, `ShouldSaveOn`), `SurfaceRefresher` (delays/skip rules) com testes de borda; manter campos/métodos usados por `IslandOutlineTests` (reflexão) e constantes exatas.
- [ ] `SysGuardHost`: extrair `SysGuardProtocol.ParseStatus/ParseResponse` puro com tabela de todas as respostas atuais (`OK PROTECTED`, `DEGRADED`, `UNPROTECTED`, `ERR AUTH n`, `ERR PARTIAL`, `ERR RESTORE PARTIAL`, `ERR LOCKOUT n`, `ERR WEAK`, desconhecido) antes de qualquer mudança no menu/pipe (que depende do §2.2).
- [ ] `ClipboardView`/`NoticeView`: testes de `ShowGlyph` por chave fixando geometria/brush (sem mudar aparência).

**Aceite:** cada extração mantém exatamente os textos/ordem/efeitos; testes caracterizam bordas; WPF testado via `WpfStaTestHost`.

### Lote 5 — Ciclo de vida do `App` por fluxos · M/G · risco médio (ordem é contrato)

**Objetivo:** reduzir `App.xaml.cs` (StartAsync ~460 linhas, OnExit/update/handoff) sem alterar ordem nem timing.

Passos em commits separados (mover idêntico primeiro, depois seams):

1. `App.StartupArguments.cs`: `StartupOptions` + `ParseSoak` movido; testes de `--soak`, valores inválidos, default 10 min, flags demo/smoke.
2. Extrair `ConfigureLogging`/`InstallExceptionHandlers` (ordem e textos idênticos).
3. Extrair `StartDemoSimulation`, `StartSysGuardAndTray`, `StartMenuShortcut` (já é bloco pequeno), `Wire...` de Baixo Acoplamento.
4. Extrair `WireAngryAndSiteGuard` (lock do desktop, site guard mode), `WirePhoneBlock` (com `PhoneBlockFlow`), `WirePomodoroNotices` (transições, semanal, tarefas), `WireClipboardCapture`, `WireSystemEvents` (um arquivo `App.SystemEvents.cs` com os métodos movidos, mesmos nomes e lambdas; depois wrapper `ISystemEventSource` se necessário).
5. **Bloco mais delicado:** extrair `RestoreAngrySession` (resume update → live state; handlers ligados antes; antes de `RefreshNow`), `PomodoroContinuity` e `SettingsTamperWatch`; manter comentários PC-01/02/03 e ordem literal.
6. Extrair `UpdateFlow`/`ShutdownSequence` com dependências injetadas (flush de notas, editing, `IUpdateService`, coordinator, capture session, unlock): métodos públicos do `App` viram wrappers finos. Testes com fakes para: falha no flush não desliga edição; falha no install restaura guardian/editing; sucesso chama shutdown uma vez; reentrância bloqueada. **Não alterar `UpdateHandshake.ConfirmStartup`**.
7. Extrair limpeza do `OnExit` em métodos privados preservando ordem linha a linha (`ShutdownResources`, `CloseWindows`); `WriteExitTrace` já no Lote 3.
8. Por fim quebrar `App` em parciais (`App.Startup.cs`, `App.Updates.cs`, `App.SystemEvents.cs`, `App.Exit.cs`) só depois de os métodos estarem estáveis.

**Gate extra:** `--smoke-test` e `--demo` manuais após cada commit; `release.ps1` só em clone/staging? não publicar por causa do lote; checklist de update/handoff/Angry. **Abortar** se qualquer ordem observável divergir.

### Lote 6 — DI e composição de widgets · M · risco médio

- [ ] `ServiceRegistration.Configure` em métodos privados por grupo, na mesma ordem atual (core → GameNotes → Budgets/Calendar/Tasks → Settings → Scheduler/Monitor → mídia demo/real → Phone → Pomodoro → Mental → Watchdog → Clipboard → Performance → Capture → Mixer/Shelf → Updates/Weather/Progress → Presenters).
- [ ] Trocar factories por construtores onde não há `Func<>`/closure, mantendo mesmos tipos/serviços/lifetimes e `demo`/real; ordem de `AddSingleton<ISystemNoticeSource>` preservada; `ClipboardReader` só em não-demo; `ShelfContext` recebe `demo ? NullFocusAudioOutput : FocusAudioOutput`; `reconcileOnCreate:false` do weekly intacto.
- [ ] Teste de equivalência de descritores (tipo/serviço/ciclo) antes/depois; teste que resolve factories (Lote 0) precisa continuar verde.
- [ ] `ShelfContext` → fábricas/descritores por widget: um widget por commit (ex.: calculadora → nowplaying → pomodoro), mantendo ordem/IDs persistidos/warm-up/distingão carregado×visível e `UiSignal`.
- [ ] Só depois dividir `ServiceRegistration` em arquivos parciais/módulos por recurso.

**Aceite:** grafo de DI idêntico, smoke/demo verdes, nenhum serviço resolvido sob demanda quebrado.

### Lote 7 — Janela e estante (alto risco; último dos refactors de UI)

- [ ] `IslandWindow.xaml.cs`: mover handlers de drag/hold/throw para `IslandWindow.Drag.cs` (partial) **sem renomear** membros usados por reflexão; extrair semântica restante para classes do Lote 4; preservar `Reposition` no-op durante `_dragging`, invalidação de `_dragMonitors` em DPI/display, `OnIslandCaptureLost`, `SaveDragPosition` (monitor escolhido), arremesso por DPI.
- [ ] `ShelfView.xaml.cs` em commits pequenos com characterization antes:
  1. helpers estáticos puros (`SameRows`, `Lefts`, `IndexAt`, `ZoneOf`) → `ShelfGeometry`/`ShelfDropZones` + testes de bordas;
  2. construção visual (`BuildTile`/badges/ghost/tray) → builders, diff mecânico;
  3. `ShelfView.Gestures.cs`/`ShelfView.Motion.cs` parciais (mover handlers/animações sem editar);
  4. `ShelfEditSession` puro (`_workingRows`, `_page`: Begin/Prune/CreateRow/Toggle/Remove/MoveToNeighbour/ApplyDropPreview/Commit) + testes de todas as regras (`DragThreshold`, zonas 12/+40, FitRows nunca vazio, `Resolve(row).Select(Id)`, página vizinha, linha vazia);
  5. `ShelfView` fica adaptador UI/gestos; `IFrameClient`/eventos permanecem.
- [ ] Testes WPF de `IslandWindow`/`ShelfView` com `WpfStaTestHost` offscreen; checklist manual DPI 100/125/150%, dois monitores, wheel, drag/drop, cancelar/commit.

**Aceite:** nenhum gesto/posição/anim­ação/tamanho diferente; `IslandOutlineTests` (reflexão) verde; diff de UI revisado visualmente.

### Lote 8 — Fronteiras Core/Windows (depois dos testes de caracterização)

Ordem sugerida, cada item independente e atrás de fixtures:

- [ ] `IslandSettings`: primeiro teste por reflexão garantindo que toda propriedade pública participa de `Equals`/hash e lista nula em `Sanitize`; só então gerar/refatorar igualdade e agrupar records — **mantendo JSON atual**. (Pode ficar para depois do Lote 5.)
- [ ] `PomodoroTimer`/`PomodoroWeeklySchedule`/`PomodoroContinuity`/`AngryPomodoro`: **não** reestruturar a máquina de estados nesta rodada. Apenas: testes de concorrência/ownership, `SaveLocked` fora do lock (snapshot) com teste, SafeEvents (Lote 2), unsubscribe no App (Lote 5), caracterização de `AlignToBlock`/forecast/restore. Extração de “dono de sessão” só em fase futura, após 2 releases estáveis.
- [ ] `MentalBridgeServer`/`MentalStateStore`: primeiro caracterizar endpoints/JSON/TLS/timers; corrigir separadamente os defeitos do §2.3; só depois dividir servidor HTTP/TLS/rotas/static e migrar store para `AtomicJsonFile` sem mudar formato.
- [ ] `WindowsClipboardService`/`ClipboardReader`: teste de protocolo do processo filho; proteger `_window`/`Handle` com lifecycle; falha de `Start` re-tentável; preservar supressão/privacidade/tempos.
- [ ] `FileActionService`: caracterizar publicação/colisão/cancelamento com falhas injetadas; depois isolar famílias e staging/publicação com rollback (correção do §2.3 em commit próprio).
- [ ] `FocusAudioOutput`: manter timeout/thread MTA; adicionar teste de abandono pós-timeout e bloquear mutações tardias por geração; não mudar constantes/faixas.
- [ ] `WindowsAudioMixerService`/`AudioMixerThread`: resetar flags de coalescência em falha de `Post`; testar `MeterScope` após dispose; manter 40 ms/thread/COM.
- [ ] `FullscreenDetector`/`WindowInspection`: caracterizar Evaluate concorrente/Dispose/DPI; validar thread em Start; não alterar heurísticas nem QUNS.
- [ ] Stores JSON (Notes/Calendar/Counter/Tasks/Budgets/GameNotes): adicionar testes de IOException/arquivo travado/campos nulos/schema futuro; corrigir catches em commits separados; **não** unificar políticas de quarentena/`_unavailable` nesta rodada.
- [ ] `Phone`: extrair cliente de stream/backoff comum com políticas explícitas só depois de testes de concorrência/Stop-Start; não mudar tópicos/payloads.
- [ ] `Updates`: `UpdateRules` script é contrato — congelar execução do script em diretório temporário com fake exe antes de extrair constantes/quote; não reordenar linhas.
- [ ] `Capture`: testes de estresse start/stop/handoff no controller; aguardar `StopAsync` no Dispose do backend (correção separada) mantendo timeouts/notificações.
- [ ] Interop: consolidar apenas assinaturas idênticas em helpers internos; não compartilhar `NativeMethods` entre projetos com TFM/estilos diferentes sem projeto comum.

### Lote 9 — SysGuard / Connect (somente após decisão §2.2 e harness VM/dois PCs)

1. Resolver §2.2 (contrato serviço↔pipe/menu) em lote de decisão com teste de contrato + VM.
2. Remover código legado morto mantendo `SystemState.RemoveProtectionDetailed/EmergencyReset`/`TryCompletePendingDelete` como API de limpeza; remover `GuardEngine`/testes legados/`WatchdogCheckInterval`/métodos mortos; não tocar em locks de instalação.
3. Unificar host SCM `ServiceHost`/`WatchdogHost` em helper `WindowsServiceHost.Run(name, onStart)` com bytes P/Invoke idênticos; depois constantes WM/GetMessage internas.
4. Fixtures douradas de protocolo Connect (frame, bulk, handshake transcript, offer/accept/chunk, discovery `GCPY`); só então extrair `ConnectSession`/`ConnectAgent` handlers de clipboard/arquivos/input mantendo literais/ordem/timeouts; `PersistentPeerLink`/`FileTransferDriver`/`InputCoordinator` extrações internas com testes de concorrência.
5. `ServiceInstaller`: extrair plano/adaptadores (`ICommandRunner`, SCM, FS, ACL) com log de efeitos e ramos de rollback testados com fakes; validação em VM Windows com falha injetada em cada efeito antes de simplificar. Não alterar ordem “para vigia → para principal”/`arquivosSubstituidos`/`component.dat`.
6. `DevicesForm` (1526 linhas): extrair fila de envio e gerenciador de links testáveis, P/Invoke de drag/drop para helper; depois presentador/partials preservando labels, atalhos, STA, janela única.
7. `SelfTest`/`ConnectSelfTest`: mover cenários para classes internas compartilhadas/fixtures; manter `--selftest` e formato OK/FAIL/SKIP; corrigir README/`verify-install.ps1`/`reset-sysguard.bat` legados.
8. Só depois: `ConnectSession` codec/handshake extração; `DevicesForm` presenter completa; `ServiceInstaller` simplificação — cada um exige dois PCs/VM.

### Lote 10 — Testes, build e documentação · P/M · risco baixo

- [ ] Separar arquivos-catch-all de teste por domínio (sem mudar asserts): `AngryAndHardeningTests` (1048 linhas), `ConnectSecurityTests` (1026), `FileTransferTests`, `InputTests`, `ConnectDiscoveryTests`, `CoordinatorTests`, `ShelfModesTests`, etc.
- [ ] Converter testes com `Thread.Sleep`/`SpinWait`/`Task.Delay` para relógio/scheduler determinístico onde há seam (InputCoordinator já aceita `nowMs`; PersistentPeerLink, CaptureController, etc.), mantendo sleeps só em fronteiras de OS.
- [ ] Tornar o teste flaky de clipboard isolado por trait/collection e atacar a causa raiz; remover a exceção de 3 tentativas só quando estabilizar.
- [ ] Limpar warnings por arquivo: CS0108 (Lote 3), xUnit1031 (converter para `async` com cuidado), CS8602 em `ConnectSecurityTests`; alinhar `TestProgram`/`TestSupport` com `dotnet test` (Skip/Theory sem InlineData).
- [ ] Consolidar versões de pacotes em `Directory.Packages.props` mantendo números exatos e remover propriedades duplicadas do `SysGuard.csproj`; não ativar `TreatWarningsAsErrors` nesta rodada.
- [ ] Docs: atualizar `docs/architecture.md`, marcar auditorias antigas como históricas/versão, remover referências a `build.ps1` inexistente, atualizar README do SysGuard/scripts legados após §2.2.

---

## 5. O que NÃO refatorar agora (ou nunca neste escopo)

- **`PomodoroTimer` (máquina de estados/relógio monotônico/geração), `IslandCoordinator`/`IslandStateReducer` (fila/prioridade/emissão), `SafeEvents` semântica:** só caracterizar e blindar assinantes; não reescrever.
- **`AtomicJsonFile`**, formatos/`schemaVersion` persistidos, `IslandSettings` JSON, `UpdateRules.BuildUpdateScript`/`ConfirmStartup`, protocolo Connect v1, tópicos/payloads de telefone, protocolo binário do `ClipboardReader`, framing do progress link.
- **`ServiceHost` estático e `ServiceInstaller`** sem VM Windows e sem resolver §2.2; não “limpá-los” para instância sem validar no SCM real.
- **Feature flags de produto** (“modo novo/velho” em UI/lifecycle), migração de dados, tradução pt/en, mudança de intervalos de timer “de passagem”, `TreatWarningsAsErrors`/pin de SDK/`Microsoft.Extensions.Hosting` na mesma janela.
- **Extrações grandes prematuras:** `ShelfContext` completo, `QuickNotesViewModel` autosave, `SettingsWindow` em seções, `FileActionService` famílias sem testes de falha, `DevicesForm` presenter, `ServiceInstaller` plano, codecs Connect — só depois dos lotes anteriores e com fixtures/gates específicos.
- **Correções dos defeitos do §2.3** não entram em commits de refatoração; vão em lotes de correção próprios, com teste que falha antes e aprovação explícita.

---

## 6. Matriz de risco e mitigação

| Área | Risco principal | Mitigação no plano |
|---|---|---|
| WPF/Dispatcher | `async void`, callback após dispose, deadlock de captura de mouse | mover código puro primeiro; testes STA offscreen; preservar `Mouse.Capture(null)`/watchdog; sem `await` após `ShutdownIsland()` |
| Timers/Pomodoro | tick atrasado, ordem de eventos, DST, corrida de donos | não tocar motor nesta rodada; caracterização JSON/grade; SafeEvents; locks em writer/continuity |
| JSON/dados | perda de dados, sobrescrita de arquivo ilegível, schema | testes de IO/arquivo travado/schema futuro antes; não mudar `AtomicJsonFile`/formatos; correções separadas |
| Update/handoff | brick de instalação, commit/tag órfão, pasta presa | testes de script/smoke; release fracionado; não alterar contrato do script/handshake; validar rollback real |
| SysGuard/serviço | timeout SCM, rollback de instalação, serviço órfão | decidir §2.2; VM Windows com falha injetada; preservar ordem/locks/limpeza legada |
| Connect/telefone | quebra de protocolo com Android/outro PC | fixtures douradas antes; não renomear campos/tópicos/tempos; testes loopback/fuzz; validação dois PCs no fim |
| Clipboard/captura | memória nativa, privacidade, bloqueio de thread | preservar flags/locks/orçamentos; testes de protocolo/falha; não tocar privacidade |
| Testes | falsa segurança/flaky/reflexão | Lote 0 resolve factories; traits e clock determinístico; nunca renomear membros refletidos sem atualizar teste; baseline registrada |
| Escopo | refactor virar feature/bugfix | um lote = um objetivo; if mudar comportamento, parar e criar lote separado; revisão de invariantes §3 |

---

## 7. Checklist manual por área (resumo)

- **Estante:** adicionar/mover/remover entre linhas, cancelar, commit, wheel, página vizinha, bloqueio por largura, DPI 100/125/150%, dois monitores.
- **Janela:** arrastar, dock esquerda/direita, arremessar→Mini, Alt+Tab durante drag, captura perdida, Win+L/desbloqueio, restart Explorer, troca monitor/DPI, clique atravessando transparência.
- **App/Pomodoro:** update com Angry ativo, handoff elevado (UAC cancelado), logoff, pausa lock/suspensão, rotina semanal inicia/encerra, prompt de retomada, Angry manual×agendado, frase de desbloqueio.
- **Notas/Clipboard:** criar/editar/flush/fechar nota, falha de save, retry, burst de clipboard, imagem/texto, gerenciador de senha ignorado, hotkeys.
- **SysGuard/Connect (quando aplicável):** VM limpa instalar/reparar/reparar versão nova/falha em cada etapa/desinstalar forçado/reboot pendente; Connect loopback+real entre dois PCs: clipboard texto/imagem, arquivo, input, revogação em voo, queda de rede.
- **Release:** `dotnet test` + smoke + zip; `gh release list`; instalar versão anterior → `Instalar atualização` → confirmar nova versão.

---

## 8. Ordem de execução recomendada (visão curta)

1. **Lote 0** segurança de verificação (test-only) + **Lote 1** release fracionado.
2. **Lote 2** eventos/locks pontuais + **Lote 3** limpeza mecânica/constantes + **Lote 4** extrações puras (um PR cada).
3. **Decisão §2.2** do SysGuard (produto) em paralelo às extrações sem SysGuard; **Lote 5** ciclo de vida do App; **Lote 6** DI/ServiceRegistration.
4. **Lote 7** janela/estante (alto risco) com checklist visual/manual.
5. **Lote 8** Core/Windows (caracterização + extrações seguras), **Lote 9** SysGuard/Connect (VM/dois PCs), **Lote 10** testes/warnings/docs.
6. Cada lote entra na `main` só depois do gate comum; releases seguem o fluxo normal (`release.ps1`, com smoke) e não são misturadas com lotes de refatoração de risco médio/alto.

> **Resumo executivo:** o plano protege primeiro o que pode quebrar o app publicado (DI, release/update, assinantes, JSON, serviço/pipe) e só depois move o código grande. Nenhum lote altera comportamento; qualquer exceção a essa regra sai do plano como correção/feature separada.
