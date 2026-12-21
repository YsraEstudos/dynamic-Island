# ROADMAP — Dynamic Island

**Atualizado em:** 21/12/2026  
**Baseline:** v0.4.77 (`main` + Release v0.4.77)  
**Fonte única de prioridades.** Este arquivo substitui os roadmaps dispersos como visão geral; os documentos antigos continuam como referência detalhada de cada trilha:

- `docs/notes-roadmap.md` — detalhamento técnico da trilha **Notas v2** (v0.5 → v1.0)
- `docs/achados-melhoria-2026-12-15.md` — backlog de engenharia/UX/performance (56 achados)
- `docs/analise-funcoes-basicas/RELATORIO.md` — auditoria de funções básicas (v0.4.40)
- `docs/qa/board.md` e `docs/redteam/*` — auditorias históricas (alguns itens já resolvidos; revalidar antes de executar)
- `docs/progress-link.md` — protocolo atual SuperPrograma → Dynamic Island
- `docs/plano-refatoracao-ultra-segura.md` — plano de refatoração sem mudança de comportamento (lotes, invariantes, gates e rollback)
- Checklist do usuário (captura de tela) + lista de ideias enviada em 21/12/2026

## Visão

Um assistente de desktop **local-first** para foco, disciplina e produtividade: a ilha fica sempre presente, entende o que está acontecendo no Windows (Pomodoro, notas, clipboard, arquivos, portas, processos e celular via ponte existente) e resolve o atrito no clique — sem nuvem obrigatória, sem telemetria e sem segredos no repositório.

## Status e prioridades

- **P0** — agora: risco de dados, quebra de fluxo central ou pedido explícito do usuário.
- **P1** — próximo: alto impacto no uso diário.
- **P2** — depois: conveniência relevante.
- **P3** — exploração/ideia.

Checkboxes: `- [x]` entregue · `- [ ]` planejado (quando aplicável, o texto indica **parcial**).

## Estado atual (v0.4.77) — o que já existe

- Ilha não fechável pelo usuário; Quit removido do menu e da bandeja; `WM_CLOSE`/`SC_CLOSE` bloqueados; apenas update, handoff elevado e logoff/desligamento do Windows encerram.
- Auto-update por GitHub Releases com confirmação de startup, rollback transacional, smoke test no build publicado e suíte de testes no `release.ps1`.
- Ícone próprio do app e criação/manutenção automática do atalho **Dynamic Island** no Menu Iniciar.
- Widgets da estante: Now Playing, Pomodoro, Calendar, Notas, Orçamento IA, File Tray, Tarefas do foco e widgets de jogo (Captura, Desempenho, Mixer, Notas do Jogo).
- Pomodoro com ciclos, perfis, descanso longo, pré-preparo, foco livre, agendamento semanal, Pomodoro raivoso (bloqueio de sites, celular e desktop), guardião oculto durante Angry.
- Clipboard em memória com atalho global `Ctrl+Alt+V`; File Tray com arrastar para a ilha e arrastar para fora; OCR ainda não existe.
- Captura de tela/gravação de tela, mixer por app, desempenho, notas rápidas, notas de jogo, Rotina Blindada/Mental, Guardion Connect.
- Base de código com ~2.700 testes nas três suítes; WPF/.NET 10; `Island.Core` sem Win32/WPF.

---

# Fase 0 — Fundação: confiabilidade e dívida P0 (agora)

Nada novo de alto risco entra antes de fechar a base que pode quebrar o app publicado.

- [ ] **P0** Exercitar os delegates factory do DI no teste (resolver factories de `ServiceRegistration` em modo demo) — evita a classe de bug da v0.4.12.
- [ ] **P0** Isolar exceções de assinantes de `Changed`/`Transitioned` no `PomodoroTimer` e scheduler; garantir transição e log mesmo com assinante com defeito.
- [ ] **P1** Revalidar os 56 achados de `docs/achados-melhoria-2026-12-15.md` contra a v0.4.77; marcar como resolvidos os que já caíram (ex.: testes no `release.ps1`, `Trace` → Serilog, ícone/atalho, notificação de foco etc.) e manter só o backlog vivo.
- [ ] **P1** Backup/exportação unificada dos dados locais (`%LocalAppData%\DynamicIsland`: notas, tarefas, calendário, orçamento, Pomodoro, configurações) + restauração testada; recuperação visível de arquivos `.bad`.
- [ ] **P1** Concluir o backlog de robustez do update: publicação retomável após falha no meio e limpeza de binários órfãos no `robocopy /E`.
- [ ] **P2** Acessibilidade e consistência de UI: idioma pt-BR/EN consistente, foco de teclado nas janelas secundárias, respeito à preferência de animação do Windows, contraste WCAG AA, tema claro/escuro.
- [ ] **P2** Revalidar/atualizar os achados de QA (área de trabalho virtual, fullscreen por monitor, watchdog de saída, clipboard flaky) com testes discriminadores.

---

# Fase 1 — Pomodoro e foco que se sustenta (pedido explícito)

## 1.1 Bloquear troca de área de trabalho no foco (P0)

Hoje `AngryDesktopLock` segura o desktop escolhido apenas no Angry, tolera 2 s fora e relê o desktop a cada 500 ms via COM não documentado.

- [ ] **P0** Estender o bloqueio de área de trabalho para o **foco normal do Pomodoro** (opção em Settings; ligado por padrão quando o usuário escolher um desktop).
- [ ] **P0** Impedir a saída durante foco travado: detectar `Win+Ctrl+←/→`, Task View/visão de tarefas e criação/troca de desktop; retornar imediatamente ao desktop do foco. Fora do foco/travado, não interferir.
- [ ] **P0** Manter o bloqueio durante o foco inteiro (inclusive pausa, se o usuário optar por pausa bloqueada) e liberar em descanso, cancelamento, desbloqueio por frase e fim do plano.
- [ ] **P1** Reduzir a latência e a dependência frágil: avaliar hook de eventos em vez de polling 500 ms; gate por build do Windows; timeout; liberar RCW; degradar com aviso claro se o Windows não suportar.
- [ ] **P1** Testes: troca para desktop vizinho, troca por atalho, novo desktop, multi-monitor, desktop de origem removido, bloqueio desligado, suspensão/retomada, build não suportado.

**Critério de aceite:** com o bloqueio ativo, sair do desktop do foco mostra a ilha de volta no desktop travado em menos de 1 s; nenhuma troca escapa por atalho/visão de tarefas; desligar a opção devolve o comportamento normal.

## 1.2 Ponto de retorno (checklist)

- [ ] **P1** Antes de interromper/pausar um foco, salvar uma frase de contexto do tipo **“Estava verificando...”** (editor rápido com sugestão do título da tarefa vinculada/objetivo).
- [ ] **P1** Ao retomar o foco (ou voltar ao desktop), mostrar a frase em destaque na ilha com ação **“Continuar daqui”**; guardar localmente por sessão/histórico curto.
- [ ] **P2** Atalho global opcional e integração com Tarefas do foco/Notas (transformar ponto de retorno em nota ou tarefa).

## 1.3 Melhorias do Pomodoro (absorve auditorias pendentes)

- [ ] **P1** Histórico, estatísticas e sequência de dias do Pomodoro + meta diária/semanal (transforma timer em método).
- [ ] **P2** Completar perfis: quantidade de pomodoros, objetivo padrão, descanso longo e sons por perfil; duplicar/reordenar/restaurar padrão.
- [ ] **P2** Confirmação/desfazer no Reset e em ações destrutivas; não apagar foco em andamento quando um agendamento dispara.
- [ ] **P2** Persistência de sessão normal fora da thread de UI (`Flush(true)` assíncrono), sem reler o arquivo a cada tick; proteger contra DST/relógio alterado/suspensão.
- [ ] **P3** Lembretes de pausa/alongamento e resumo diário de foco na ilha.

---

# Fase 2 — Notas, Clipboard e OCR (pedido: “melhorar o notas” + “clipboard com muitas mais utilidades”)

## 2A. Notas v2 (absorve `docs/notes-roadmap.md`, v0.5 → v1.0)

Ordem recomendada; o detalhamento de armazenamento, migração e testes está no documento original.

- [ ] **P0/v0.5 — Dados seguros:** `INotesStore` orientado a operações (`Upsert`/`Delete`/lote com `expectedRevision`), `FolderNotesStore`, migração v1→v2 com journal e ponto de commit único, diário de rascunho resistente a kill, backup/restore testado, lixeira/Undo, limites de tamanho e disco cheio.
- [ ] **P1/v0.6 — Ilha composta:** nota fixada no modo ocioso, segmentos clicáveis, controlador único de clique/hold/drag/release, largura medida (240 DIP), modo discreto em sessão bloqueada, acessibilidade por segmento.
- [ ] **P1/v0.7 — Tempo:** lembretes com identidade de ocorrência, DST/dia 31/suspensão/relógio alterado, notificações com POC de `AppNotificationManager`, tela Hoje, `AgendaItem` e escrita no Calendar.
- [ ] **P2/v0.8 — Captura:** parser de captura (`#tag`, checklist, `!`, `@data`), templates, anexos seguros, extração do editor de Quick Notes, multi-seleção e sidebar.
- [ ] **P2/v0.9 — Organização:** Markdown seguro e checklist com fonte única, tags, busca indexada (p95 < 80 ms com 5k notas), histórico de versões, links por Id e nota flutuante.
- [ ] **P3/v1.0 — Portabilidade local:** backup/restore completo, export/import, desempenho, acessibilidade e instalação; nenhuma chamada de rede no subsistema de notas.

## 2B. Clipboard inteligente + estante com badges

- [ ] **P1** Classificador em memória ao capturar item: `ClipCategory` = `[CMD]`, `[MAPA]`, `[LINK]`, `[ERRO]`, `[VALOR]` (moedas/preços). Preservar exclusão de gerenciadores de senha.
- [ ] **P1** Shelf UI (`Ctrl+Alt+V`): pílula colorida de categoria e botões de ação rápida no hover (terminal, mapa, globo, busca).
- [ ] **P1** Busca real e filtro por categoria no histórico; opção de fixar/favoritar e (P2) persistência opt-in com aviso de privacidade e limite de itens.
- [ ] **P1** Conversor automático de paths copiados: `C:\Users\Nome\projeto\arquivo.json` →
  - [ ] `C:/Users/Nome/projeto/arquivo.json` (POSIX/WSL)
  - [ ] `C:\\Users\\Nome\\projeto\\arquivo.json` (escapado)
  - [ ] `file:///C:/Users/Nome/projeto/arquivo.json` (URI)
- [ ] **P1** Sanitizador de comandos de terminal/código: remover prompts (`$`, `>`, `#`), trocar aspas tipográficas por retas, remover quebras de linha acidentais; mostrar prévia/desfazer antes de substituir o clipboard.
- [ ] **P1** Detector de endereços/CEP/coordenadas (logradouros com número, `^\d{5}-?\d{3}$`, `lat, lon`) com botão **Ver no Maps** (Google Maps/Bing Maps via URL escapada).
- [ ] **P1** Detector de erros: hex `0x...`, códigos (`NW-4012-AUTH`, `EADDRINUSE`), exceções (`NullReferenceException`, `TypeError`) com botão **Buscar Solução**.
- [ ] **P1** Recuperador de URLs quebradas por OCR (espaços em `https : //`, `www.`/TLD sem esquema) validando com `Uri.TryCreate` e oferecendo **Abrir Link**.
- [ ] **P2** Detecção de CJK/cirílico com botão **Traduzir** (Google Translate em URL, `sl=auto&tl=pt`).

## 2C. OCR nativo e Snip-to-Text (“Letra”)

- [ ] **P0/POC** Provar `Windows.Media.Ocr` no build publicado sem MSIX: carregar `OcrEngine.TryCreateFromUserProfileLanguages()`, medir tempo e listar idiomas instalados; se indisponível, definir fallback/limite documentado (o roadmap de notas já alertava sobre a dependência de identidade de pacote).
- [ ] **P1** OCR ao copiar imagem (`Clipboard.ContainsImage()`): extrair texto offline e mostrar na cápsula **“Texto detectado na imagem [Copiar Texto]”**; um clique copia.
- [ ] **P1** Overlay de recorte fullscreen leve: janela WPF transparente com fundo escurecido, seleção retangular elástica, captura via `Graphics.CopyFromScreen`/bitmap em memória e descarte imediato sem vazamento.
- [ ] **P1** Atalho global de recorte (ex.: `Ctrl+Alt+X`; verificar conflitos com `Ctrl+Alt+V/N/G/P/R`) + integração na cápsula: prévia `✓ Copiado: "trecho"` por ~2,5 s e recolhimento suave.
- [ ] **P1** Alimentar o pipeline de higienização (2B) e as ações contextuais também para texto vindo do OCR.
- [ ] **P2** OCR em arquivos de imagem/PDF pelo catálogo de ações de arquivo (extensão do item C51 da auditoria).

**Critério de aceite:** recorte de erro no terminal → texto na área de transferência em < 100 ms (após aquecimento), sem rede e sem binários de terceiros; bitmaps liberados ao fechar o fluxo.

## 2D. Holding Dock / File Tray (já existe em parte)

O File Tray atual já recebe arquivos arrastados na ilha, guarda até 24 caminhos em memória e permite arrastar para fora (`DoDragDrop`).

- [ ] **P1** Miniaturas visuais para imagens e ícones por tipo; contagem e indicação clara do que está “seguro” na ilha.
- [ ] **P2** Persistência opt-in do tray entre reinícios (hoje some ao fechar), fixar/desafixar e limpar com confirmação.
- [ ] **P2** Arrastar múltiplos itens de uma vez e soltar em apps web/Explorer com texto/caminho quando o destino não aceitar `FileDrop`.

---

# Fase 3 — Ferramentas de desenvolvimento e automação do Windows

## 3.1 Radar de portas / Port in Use Quick-Killer (checklist)

- [ ] **P1** Monitorar/consultar portas comuns (3000, 5000, 8000, 5432, 8080 e lista configurável) via `IPGlobalProperties.GetActiveTcpListeners()` + `Process.GetProcessById()`.
- [ ] **P1** Ao detectar porta presa por processo zumbi ou falha de bind conhecida, mostrar `Porta 8000 ocupada: python.exe (PID 14220) [Encerrar]` com ação de encerrar o processo órfão em um clique (confirmação para processos do sistema/elevados; nunca matar a própria ilha por engano).
- [ ] **P2** Atalho/comando na estante para “Radar de portas” sob demanda, com lista de portas e PIDs.

## 3.2 Terminal Sentinel + aviso de tarefa de agentes (checklist: Codex/Claude)

- [ ] **P1** Wrapper/CLI auxiliar minúsculo (`di run -- <comando>` ou alias) que envia `start`/`end` por **Named Pipe local** (reutilizar o padrão seguro de `docs/progress-link.md`, sem porta de rede).
- [ ] **P1** Cápsula: spinner discreto + cronômetro enquanto o processo roda.
- [ ] **P1** Sucesso (exit 0): pulso verde por ~3 s (`Build concluído (42s)`). Falha: vermelho + aviso fixo `Falha no comando [Ver log]`; clique foca a janela do terminal.
- [ ] **P1** Detectar o término de tarefas de **Codex/Claude Code** (via wrapper, hooks do agente ou observação de processo) e avisar na ilha com o mesmo padrão de sucesso/falha.
- [ ] **P2** Fila de agentes: enfileirar comandos/tarefas de agentes, mostrar posição/estado na estante, iniciar o próximo ao terminar, permitir cancelar/reordenar (primeiro definir escopo: fila de processos locais ou integração com agentes).

## 3.3 Desbloqueador de arquivos (item 13)

- [ ] **P1** Quando o Windows informar arquivo em uso, identificar o(s) processo(s) que o mantêm aberto via Restart Manager (`RmStartSession`/`RmRegisterResources`/`RmGetList`) e exibir na ilha `arquivo X está aberto por Y (PID)` com ação para encerrar o processo ou copiar o caminho.
- [ ] **P2** Também oferecer a partir do menu de contexto do File Orbit/File Tray para qualquer arquivo selecionado.

## 3.4 Auto-Unpacker de Downloads (item 4)

- [ ] **P1** `FileSystemWatcher` em `%UserProfile%\Downloads` aguardando conclusão do download de `.zip`, `.tar.gz`/`.tgz` e `.rar`.
- [ ] **P1** Expansão da ilha: `novo-arquivo.zip [Extrair Aqui] [Extrair e Apagar Zip] [Abrir Pasta]`; reutilizar `FileActionService.Extract` para ZIP/TAR; RAR depende de biblioteca/ferramenta externa (avaliar licença/portabilidade antes).
- [ ] **P1** Segurança: proteção contra path traversal/zip bomb, ignorar arquivos ainda em escrita, resolver conflitos de nome, nunca apagar o compactado em caso de falha e respeitar espaço em disco.
- [ ] **P2** Configuração para desligar o watcher e escolher pasta monitorada.

## 3.5 Avisos rápidos do sistema

- [ ] **P1** **Detector de VPN desconectada** (checklist): monitorar conexões VPN cadastradas; se uma cair, expandir aviso na ilha (evento `NetworkChange`/Network List Manager, sem polling pesado) e oferecer reconectar quando possível.
- [ ] **P1** **Idioma do teclado** (checklist): ao alternar o layout ativo, mostrar `PT-BR` ou `EN-US` na cápsula (via `GetKeyboardLayout`/WinEvent do foreground), respeitando pausa/tela cheia/reduzir animações.
- [ ] **P1** **Detector de aplicativo travado** (checklist): se a janela ativa ficar “não respondendo” por um limiar, avisar na ilha com opções aguardar/encerrar; excluir jogos fullscreen e diálogos do sistema.
- [ ] **P2** **Trava ativa de câmera e microfone** (item 6): detectar captura de microfone/webcam em segundo plano por mais de ~5 min sem janela de chamada em foco; mostrar `Microfone aberto por msedge.exe [Cortar Acesso]` usando a API de áudio do sistema (silenciar/encerrar sessão de entrada; não desabilitar dispositivo permanentemente).

---

# Fase 4 — Celular, integrações e conteúdo local

Itens que dependem do app Android/FCM/ponte existente com o celular. O subsistema de notas continua local; essas integrações ficam em trilha separada.

- [ ] **P2** **Termômetro de carregamento** (item 9): no Android, ao plugar o carregador acordar por evento de bateria e verificar a cada ~15 min **somente enquanto carrega**; avisar “100%, pode tirar”, “carga lenta (cabo ruim?)” e “43 °C, tire da capa” (nível/temperatura do broadcast do sistema).
- [ ] **P2** **Enviar para o PC** (item 10): compartilhar link/texto/imagem pelo share sheet do Android → clipboard ou File Tray da ilha; incluir tile “enviar clipboard” que abre activity transparente por instantes (Android bloqueia leitura de clipboard em segundo plano).
- [ ] **P2** **Chamada silencia o PC** (item 11): estado de chamada (tocando/em ligação) pausa o Now Playing, abaixa o jogo no mixer e retoma ao terminar; nome do contato só com permissão de contatos.
- [ ] **P2** **Achar o celular** (item 12 / checklist): botão na ilha envia push de alta prioridade para tocar + uma única leitura da última localização conhecida (sem GPS contínuo); o Find My Device já faz o básico.
- [ ] **P2** **Sincronia com o SuperPrograma** (checklist; item truncado como “PARA BAI…”): hoje existe apenas progresso unidirecional Suite → ilha (`docs/progress-link.md`); esclarecer o requisito completo antes de implementar (provavelmente sincronização de tarefas/arquivos ou disparo de download) e reutilizar o named pipe seguro.
- [ ] **P2** **Leitor RSS local** (item 14): cadastrar sites/blogs, buscar feeds localmente, guardar artigos offline e agrupar por assunto/tags; notificação discreta na ilha para novos artigos; nada de conta ou nuvem.

---

# Fase 5 — Estante, aparência e experiência diária

- [ ] **P1** **Ordem dos widgets arrastável na estante** (checklist): arrastar para reordenar com persistência em `settings.json`, indicador de posição e alternativa por teclado; atualizar `IslandSettings.Equals/GetHashCode`.
- [ ] **P1** **Modo transparente e modo de vidro fosco** (checklist): opções de aparência na ilha (vidro fosco via Acrylic/Mica quando suportado, transparência ajustável, fallback sólido em alto contraste/tela cheia e baixo custo de GPU; lembrar que a janela layered limita blur nativo — validar com protótipo).
- [ ] **P1** **Lista de tarefas do dia na estante** (checklist): widget simples com itens do dia, marcar/desmarcar, adicionar rápido; decidir se reutiliza `FocusTaskBoard` ou é uma lista diária separada (não duplicar conceitos com Tarefas do foco).
- [ ] **P2** Auditoria de UX: Settings com busca, tela Sobre/versão, ajuda de primeira execução, atalhos globais listados/remapeáveis, confirmação/desfazer em resets, pausa com duração.
- [ ] **P2** Multi-monitor: salvar posição por identidade do monitor (não por índice), lembrar DPI/escala, tratar mudança de resolução e RDP/sessão remota.
- [ ] **P2** Revisão de notificações: duração/agrupamento, não perder urgentes em suspensão sem decisão explícita, respeitar tela cheia/jogos.

---

# Fase 6 — Engenharia, desempenho e qualidade contínua

- [ ] **P1** CI/qualidade: manter suítes Gates no release; testes de integração do fluxo criar → salvar → reiniciar → recuperar notas; smoke dedicado de notas; soak exercitando notas/lembretes/busca.
- [ ] **P1** Performance: mixer em 20 Hz com dedupe por epsilon; checkpoint do Pomodoro fora da UI; `SettingsTamperWatch` sem polling desnecessário; watchdog de exit não abortar flush de persistência.
- [ ] **P2** Revisão de segurança local: pipes apenas para o usuário atual (ACL), tokens/chaves só via DPAPI/arquivo fora do repo, validação de URLs de update, limites de download/extract, jamais executar comando vindo de clipboard sem confirmação.
- [ ] **P2** Documentação viva: atualizar `README.md` e `docs/architecture.md` a cada trilha entregue; manter este ROADMAP como única visão geral e marcar itens concluídos com `[x]`.

## Ordem sugerida dos próximos lotes

1. **Lote 1 — Foco imediato:** P0 da Fase 0 + bloqueio de área de trabalho no Pomodoro (1.1) + Ponto de retorno (1.2).
2. **Lote 2 — Utilidades de dev/Windows:** Radar de portas (3.1) + Terminal Sentinel/Codex-Claude (3.2) + Desbloqueador de arquivos (3.3) + idioma do teclado + VPN + app travado (3.5).
3. **Lote 3 — Clipboard e texto:** classificação/badges + paths + sanitizador + Maps + erros + URLs + tradução (2B) e POC/recorte/OCR (2C).
4. **Lote 4 — Dados e arquivos:** Notas v2 v0.5 (2A) + Auto-Unpacker (3.4) + evolução do Holding Dock (2D).
5. **Lote 5 — Celular e conteúdo:** itens da Fase 4 (dependem de mudanças no app Android/FCM) + RSS.
6. **Lote 6 — Estante/UX:** reordenar widgets, modos transparente/vidro, lista de tarefas do dia e auditoria de UX (Fase 5).

---

# Anexo — Checklist da captura (0/14)

Os 13 itens visíveis na captura, mapeados para este roadmap; a captura indica 14 itens, mas o 14º está cortado na imagem.

| # | Item da checklist | Onde entra | Situação atual |
|---|---|---|---|
| 1 | Ordem dos widgets arrastável na estante | Fase 5 | Planejado |
| 2 | Modo transparente e modo de vidro fosco | Fase 5 | Planejado (protótipo de blur necessário) |
| 3 | Lista de tarefas do dia na estante, com marcar/desmarcar | Fase 5 | Planejado (distinto de Tarefas do foco) |
| 4 | Colocar no Dynamic Island sincronia com o SuperPrograma para Bai… *(truncado)* | Fase 4 | Parcial: progresso Suite → ilha já existe; requisito a esclarecer |
| 5 | Fila de agentes | Fase 3.2 | Planejado |
| 6 | Radar de portas | Fase 3.1 | Planejado |
| 7 | “Tocar celular” para achá-lo | Fase 4 | Planejado (depende do app Android/FCM) |
| 8 | Avisa quando uma tarefa do Codex ou Claude Code terminar | Fase 3.2 | Planejado |
| 9 | Clipboard com muitas mais utilidades | Fases 2B/2C | Parcial: histórico + atalho `Ctrl+Alt+V` já existem |
| 10 | Detector de VPN desconectada | Fase 3.5 | Planejado |
| 11 | Idioma do teclado (PT-BR ou EN) | Fase 3.5 | Planejado (existe aviso de Caps Lock como precedente) |
| 12 | Detector de aplicativo travado | Fase 3.5 | Planejado |
| 13 | Ponto de retorno (“Estava verificando…”) | Fase 1.2 | Planejado |
| 14 | *(não visível na captura)* | — | A confirmar com o usuário |

---

# Decisões e não objetivos

- **Local-first:** dados em `%LocalAppData%\DynamicIsland`; sem conta, login, telemetria ou nuvem obrigatória. Recursos de celular usam a ponte/FCM já existente e ficam isolados do subsistema de notas.
- **Nada de segredo no repositório:** chaves FCM, tokens, `.pfx` e credenciais ficam fora do Git; segredos existentes continuam via DPAPI/arquivo dedicado.
- **Ações destrutivas** (fechar processo, apagar compactado, limpar clipboard, resetar dados) exigem confirmação ou Undo quando houver risco.
- **Fora do escopo atual:** editor Wiki/Notion, sincronização de notas em nuvem, compartilhamento público, OCR por Tesseract/bibliotecas pesadas como padrão, IA local para resumir/classificar, substituição do Find My Device por rastreamento contínuo.
- **Regra de atualização deste arquivo:** ao entregar um item, trocar `[ ]` por `[x]` e registrar a versão em que saiu; itens descartados saem do roadmap e ficam em `docs/achados-melhoria-*` com o motivo.
