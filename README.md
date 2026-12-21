# Dynamic Island for Windows

Ilha flutuante inspirada na Dynamic Island, nativa (C# / .NET 10 / WPF), centralizada no topo do monitor.
Mostra volume, música em reprodução (qualquer player que exponha sessão de mídia ao Windows) e controles.

Também expande suavemente para avisar quando o Caps Lock é ativado/desativado e quando dispositivos Bluetooth
ou USB conectam/desconectam. O aviso mostra um ícone e o nome do dispositivo por 3 segundos (configuração
`noticeSeconds`), depois recolhe. A enumeração inicial é silenciosa e interfaces do mesmo dispositivo são agrupadas
para evitar avisos repetidos. Bluetooth pareado sem conexão não gera aviso. Como os demais avisos normais, esses
eventos respeitam pausa, tela cheia, Mini e painéis abertos; a opção de reduzir animações continua sendo respeitada.
Em tela cheia a ilha se esconde conforme **Settings → Hide in fullscreen**; quando o primeiro plano é um jogo em tela
cheia ela se esconde sempre, mesmo com essa opção desligada. O Pomodoro não abre mais janela de transição: a mudança
de fase só mostra um aviso curto e discreto na cápsula.
O modo `--demo` mostra exemplos desses avisos sem alterar teclado ou dispositivos.

## Executar
```
dotnet run --project src/Island.App            # integração real (mídia + volume)
dotnet run --project src/Island.App -- --demo  # serviços simulados (sem tocar música)
dotnet run --project src/Island.App -- --soak=10  # teste de estabilidade (10 min, eventos simulados); resultado em %LocalAppData%\DynamicIsland\logs
dotnet test
```
Configurações: ícone da bandeja → Settings. Arquivo: `%LocalAppData%\DynamicIsland\settings.json`. Logs em `%LocalAppData%\DynamicIsland\logs`.

## Instalar e atualizar (auto-update)
O app se atualiza sozinho pelas Releases do GitHub (`YsraEstudos/dynamic-Island`). Não há MSIX, certificado nem senha: cada Release tem um único arquivo `DynamicIsland-X.Y.Z-win-x64.zip` com o app compilado.

**Instalar (uma vez):** instale o .NET 10 Desktop Runtime, baixe o `.zip` da última Release em https://github.com/YsraEstudos/dynamic-Island/releases, extraia em `%LocalAppData%\Programs\DynamicIsland` (uma pasta onde o seu usuário pode gravar; não use Program Files) e abra `DynamicIsland.exe`. O atalho **Dynamic Island** no menu Iniciar (com o ícone do app) é criado e mantido pelo próprio app ao abrir pela pasta de instalação. Em Settings, a chave "Start with Windows" inicia junto com o Windows.

**Como o app se atualiza:**
1. Ao iniciar (30 s depois) e a cada 6 h, ele consulta `https://api.github.com/repos/YsraEstudos/dynamic-Island/releases/latest`.
2. Se a tag (ex.: `v0.4.2`) for maior que a versão em execução e a Release tiver um asset `.zip`, o clique direito da ilha mostra **Instalar atualização (vX.Y.Z)**. **Verificar atualizações** (no menu e em Settings → UPDATES) consulta na hora.
3. Install baixa o zip para `%LocalAppData%\DynamicIsland\updates` (só de HTTPS em github.com ou githubusercontent.com), descompacta e fecha o app. Um PowerShell oculto espera o app sair, copia os arquivos sobre a pasta de instalação e abre o app de novo. O resultado fica em `%LocalAppData%\DynamicIsland\logs\update-install.log`; as sobras do download são apagadas na próxima abertura.
4. Com o Pomodoro raivoso travado, Install pede a frase de desbloqueio.
O repositório pode ser trocado pela chave `updateRepository` do `settings.json`. A versão em execução vem de `<Version>` em `Directory.Build.props`.

**Publicar uma versão nova** (uma linha; quem usa o Claude Code só pede "publique uma versão nova", ver `CLAUDE.md`):
```
.\release.ps1                  # sobe o último número (0.4.1 -> 0.4.2)
.\release.ps1 -Version 1.0.0   # ou escolhe o número
```
O script sobe `<Version>`, roda `dotnet publish` (win-x64, dependente de framework), gera o zip em `release-out\`, faz commit + tag `vX.Y.Z` + push e cria a Release com o zip (`gh release create`). Precisa de `dotnet`, `git` e `gh` (GitHub CLI) logado em uma conta com acesso ao repositório. As instalações existentes veem a Release na próxima verificação.

**Se algo falhar:** veja `%LocalAppData%\DynamicIsland\logs\update-install.log` (instalação) e `island-AAAAMMDD.log` (verificação/download). Causas comuns: o app instalado numa pasta sem permissão de escrita; a Release sem `.zip`, marcada como rascunho ou pré-release (`releases/latest` ignora esses); tag que não é `vX.Y.Z`.

**Armadilhas do auto-update (não repetir):** em v0.4.8 e v0.4.9 a ilha ficou fechada depois de "Instalar atualização". A causa estava no próprio app, não no processo de publicação: uma instância travava ao fechar e segurava os arquivos, a cópia falhava e o script não reabria o app. Regras para quem mexer nisso:
- Ao fechar, o app solta a captura do mouse antes de destruir janelas, e `OnExit` tem um watchdog que força a saída após 5 s (`src/Island.App/App.xaml.cs`). Não remova nenhum dos dois.
- O script de update (`UpdateRules.BuildUpdateScript`) precisa parar toda instância ainda aberta na pasta de instalação antes de copiar, e reabrir o app mesmo se a cópia falhar. Os testes em `UpdateRulesTests` cobrem essa ordem.
- A instalação é uma transação: o script espelha a pasta instalada em `DynamicIsland.previous`, copia a versão nova, abre o app e espera até 120 s pela confirmação da nova versão (`%LocalAppData%\DynamicIsland\update-state\confirmed.txt`, escrito por `UpdateHandshake.ConfirmStartup` no fim de `StartAsync`). Se a cópia falhar, se o app novo fechar ou não confirmar, o script restaura o backup, reabre a versão anterior e grava `result.txt`; a abertura seguinte mostra "Atualização desfeita". Se nem o backup der certo, nada é tocado. **Toda versão nova precisa continuar chamando `ConfirmStartup`**: sem isso o script da versão anterior a desfaz.
- O script que roda é o da versão **instalada**. Uma correção no script só vale para a atualização seguinte à versão que a contém; a passagem para ela ainda usa o script antigo.
- Antes de culpar o update, leia `update-install.log`. `robocopy failed with code 8` ou `9` significa arquivos em uso, e quase sempre há uma instância antiga aberta.
- Não publique sem testar a atualização de verdade: instale a versão anterior, rode "Instalar atualização" e confirme que o app volta na nova.
- **v0.4.12 foi publicada com o app que não abre.** `QuickNotesWindowManager` pedia um `Func<bool>` que ninguém registrou na injeção de dependência (`ServiceRegistration`). Compila, os testes passavam, e o app fechava no `OnStartup`: o `DispatcherUnhandledException` engole o erro, então nem aparece janela de falha, só `Unable to resolve service for type ...` no `island-AAAAMMDD.log`. Quem foi o culpado não foi o auto-update: o build já estava quebrado. Regras para não repetir:
  - Ao mexer em construtor de classe registrada em `ServiceRegistration.Configure`, registre também cada dependência (use `s.AddSingleton(sp => new X(...))` quando o construtor pede delegates, `Func<>` ou valores simples). `ServiceRegistrationTests` valida o grafo inteiro (`ValidateOnBuild`) em modo demo e real: se ele falhar, o app não abre.
  - `release.ps1` agora abre o build **publicado** com `DynamicIsland.exe --smoke-test` (startup real com serviços falsos, ao lado da instância aberta, sai com 0 após ~3 s ou com 1 na primeira exceção) e **aborta antes do commit, tag e Release** se não abrir. Não remova esse passo nem publique zip gerado por outro caminho.
  - Teste a abertura de qualquer build antes de publicar: `dotnet publish src/Island.App/Island.App.csproj -c Release -r win-x64 --self-contained false -o $env:TEMP\di-teste`, depois `& $env:TEMP\di-teste\DynamicIsland.exe --smoke-test; $LASTEXITCODE` (precisa imprimir 0).
  - Se o app instalado "não abre", leia primeiro o `island-AAAAMMDD.log` (e `island-AAAAMMDD_001.log`): uma exceção `Unhandled UI exception` perto da hora da abertura é o build, não o update. Para voltar, reinstale o zip da Release anterior em `%LocalAppData%\Programs\DynamicIsland`.

## Proteção de dados locais

O token do celular nas configurações e a chave privada do FCM usam DPAPI, vinculada ao usuário atual do Windows. O aplicativo aceita credenciais em texto como antes: protege o token no próximo salvamento e importa a chave privada no primeiro envio. Ao transferir para outro usuário ou computador, cole novamente o token e copie uma nova chave JSON original. Não compartilhe os arquivos de credenciais.

Uma falha de leitura de configurações, contador, agendamentos ou orçamentos não autoriza sobrescrever o arquivo com valores padrão. Os adaptadores preservam JSON corrompido em `.bad` antes de recriar os dados. O widget de orçamentos informa quando a leitura falhou e bloqueia a edição até reiniciar e carregar os dados com sucesso.

O atualizador verifica que o pacote pertence ao repositório configurado e confere SHA-256 quando a release fornece `digest`. Releases antigas sem esse campo continuam compatíveis. Download e extração precedem o salvamento final das notas; o instalador externo só começa após esse salvamento.

## Progresso da Suite (SuperPrograma)
Tarefas longas da Suite (corte de vídeo, extração de quadros, junção de imagens, conversão) mostram o progresso na ilha. A Suite faz o trabalho; a ilha só mostra.
- **Barra na cápsula**: uma linha fina na borda, com o percentual à esquerda quando não há pomodoro nem clima. Some sozinha quando não há tarefa ativa.
- **Widget Tarefas** (Personalizar estante): até três tarefas, com barra, percentual e tempo restante. Tarefa concluída fica 4 s na lista.
- **Aviso**: a ilha só expande quando a tarefa termina (check) ou falha (ícone laranja).

Protocolo, pipe e limites: `docs/progress-link.md`.

## Estrutura
- `Island.Core` – regras (IslandCoordinator, reducer, prioridades). Sem WPF/Win32.
- `Island.Windows` – adaptadores (Windows.Media.Control, Core Audio/NAudio, monitores, janela overlay, JSON de configurações).
- `Island.App` – WPF: janela, views, molas (springs), tray, configurações.
Ver `docs/architecture.md`.

## Estante (shelf)
Clique na ilha para abrir. Widgets: Now Playing, Pomodoro, Calendar, Notas, Orçamento IA, File Tray, Tarefas do foco e os widgets para jogo (Captura, Desempenho, Mixer, Notas do Jogo; veja "Widgets para jogo"). Clique direito: Personalizar estante, Abrir área de transferência
(atalho global Ctrl+Alt+V), Tarefas do foco, Verificar atualizações / Instalar atualização (este só aparece quando há uma Release mais nova com `.zip` no GitHub), Abrir configurações. A ilha não é fechável: não há Quit no menu nem na bandeja, e tentativas de fechar a janela (Alt+F4, `WM_CLOSE` ou `Close()`) são ignoradas. Só o Instalar atualização, o reinício elevado e o desligamento/saída do Windows a encerram; o Gerenciador de Tarefas ainda pode finalizar o processo à força. Histórico do clipboard fica só na memória (itens de gerenciadores de senha são ignorados).
Não implementado: conversão de arquivos. O clima existe no modo ocioso (veja "Modo ocioso").

## Widgets para jogo
Quatro widgets da estante pensados para quem joga com a ilha em outra tela ou num canto. Adicione-os em Personalizar estante. Nenhum lê a memória nem injeta código em outro processo (nada que um anticheat deva marcar). Em `--demo` todos usam serviços falsos. A ilha só amostra dados enquanto o widget está visível (ou, no Desempenho, enquanto o alerta está ligado): em repouso não há timer ligado.

### Captura (`capture`)
- **Print** (Ctrl+Alt+P ou botão): PNG do monitor em primeiro plano em `%UserProfile%\Pictures\DynamicIsland\Capturas`. A miniatura do último print aparece no widget; clicar abre o arquivo, e há botão para copiar a imagem.
- **Gravação** (Ctrl+Alt+R ou botão): MP4 do monitor, com ponto vermelho pulsando e cronômetro mm:ss. A ilha avisa quando o print é salvo e quando a gravação começa/termina.
- Implementação: GDI + Media Foundation (Sink Writer), sem dependência extra. 30 fps, no máximo 1920x1080, bitrate de 2 a 12 Mbps. Código em `Island.Core/Capture`, `Island.Windows/Capture` e `Views/Widgets/CaptureWidget`.
- **Limites:** jogo em **tela cheia exclusiva (DirectX exclusivo) sai preto**, tanto no print quanto no vídeo; use janela sem bordas (borderless). Sem áudio, sem cursor, e o overlay da ilha aparece na captura. Atalhos fixos no código; se estiverem em uso por outro app o widget avisa. O próximo passo natural é migrar a captura para a Windows.Graphics.Capture.

### Desempenho (`performance`)
- Mostra CPU %, GPU %, temperaturas de CPU e GPU, RAM e VRAM, com barras animadas e um histórico (sparkline) de 60 amostras.
- **Alerta de temperatura:** a ilha expande com "GPU 87 °C" (ou CPU) quando passa do limite. Padrão 85 °C (CPU) e 83 °C (GPU), com histerese de 5 °C para rearmar e no mínimo 60 s entre avisos do mesmo sensor. No widget: botão **Alerta**, ‹ › ajustam ±1 °C, a roda do mouse ±1 (Shift ±5). É um aviso normal: respeita pausa e tela cheia. Configuração em `%LocalAppData%\DynamicIsland\performance.json`.
- Fontes (sem admin e sem driver próprio, de propósito: o WinRing0 do LibreHardwareMonitor é bloqueado pelo Defender e marcado por anticheats): CPU por `GetSystemTimes`, RAM por `GlobalMemoryStatusEx`, GPU NVIDIA por NVML (`nvml.dll` do driver; carga, temperatura e VRAM), GPU Intel/AMD pelos contadores "GPU Engine" via PDH (só carga), temperatura de CPU pelos contadores "Thermal Zone Information" (só zonas com "CPU" no nome).
- **Limites:** sem sensor disponível o widget mostra "—", nunca falha. Em muitos PCs a zona térmica de CPU não existe, então a temperatura de CPU some. A temperatura de GPU só existe em NVIDIA. A leitura de temperatura de CPU e de GPU NVIDIA ainda não foi validada em hardware real. Com o alerta ligado (padrão) o app lê ~840 contadores de GPU a cada 3 s (custo de CPU não medido). O aviso não tem ícone.

### Mixer (`mixer`)
- Volume por aplicativo: ícone, nome, **slider**, **mudo** e **medidor de pico** animado. Ordem: app em primeiro plano, depois quem está tocando, depois sessões inativas (esmaecidas). Três linhas por vez, rolagem com a roda do mouse. O botão Mutar/Ligar Discord só aparece enquanto o Discord tem uma sessão de áudio.
- Orientado a eventos (sessões novas, mudança de volume, troca do dispositivo de saída padrão). Todo o COM roda numa thread MTA própria; o medidor de pico (40 ms) só roda com o widget visível e som tocando.
- **Limites:** sem seletor de dispositivo de saída (exigiria a API não documentada PolicyConfig) e sem volume preferido por app. A ordem pelo app em primeiro plano só atualiza quando algo muda (não há hook de foco). Código em `Island.Core/Audio`, `Island.Windows/Audio/WindowsAudioMixerService` e `Views/Widgets/MixerWidget`.

### Notas (`quicknotes`)
- O widget (340 DIP) tem uma **barra de captura**, as duas notas mais recentes (clique numa para abri-la no app) e **Abrir app**. Os dois botões abrem janelas que **crescem a partir do widget** (`WindowMorph`: o cartão sai do retângulo do widget na tela e se expande; ao fechar, encolhe de volta).
- **Captura rápida:** a ilha não ativa (WS_EX_NOACTIVATE), então não recebe teclado; a barra abre a mini-janela `QuickCaptureWindow` (Enter salva, Shift+Enter quebra linha, Ctrl+Enter continua no app, Esc fecha; cor e fixar). O atalho global **Ctrl+Alt+N** abre a mesma janela.
- **App de notas** (`QuickNotesWindow`): lista com cor, prévia, etiquetas, progresso do checklist e idade; abas Notas/Arquivo/Lixeira com contagem; busca (Ctrl+F); fixar, arquivar, lixeira, restaurar, esvaziar lixeira; checklist (Enter adiciona item); autosave com "Tentar salvar de novo". Ctrl+N cria, Esc fecha, Delete manda para a lixeira.
- O editor abre assim que você pede uma nota nova; a nota só passa a existir quando tem conteúdo (rascunho vazio não é salvo). Dados em `%LocalAppData%\DynamicIsland
otes.json`.

### Notas do Jogo (`gamenotes`)
- Notas (checklist com marcar, fixar e apagar) amarradas ao jogo em primeiro plano; voltando ao jogo, as notas dele reaparecem. O widget lembra o último jogo, então continua mostrando as notas dele quando você dá alt-tab para a ilha. ‹ › navegam entre jogos com notas e dá para fixar um jogo à mão se a detecção errar.
- **Como digitar:** a ilha não ativa (WS_EX_NOACTIVATE), então não recebe teclado. O botão **+** e o atalho global **Ctrl+Alt+G** abrem uma janela própria (Enter adiciona, Esc fecha), a mesma solução das Notas. Se o atalho estiver em uso o widget avisa e o botão + continua funcionando.
- **Detecção do jogo:** um jogo em `GameProcesses` (Settings) sempre vale; depois são descartados navegadores, editores, Office, shell e a própria ilha; depois vale processo em tela cheia ou borderless. **Um jogo em janela comum só é detectado se estiver em `GameProcesses` ou se for fixado à mão.** A chave do jogo é o nome do processo (sem `.exe`, minúsculo).
- Dados em `%LocalAppData%\DynamicIsland\gamenotes.json` (escrita atômica; arquivo corrompido vai para `.bad`). Limites: 200 notas por jogo, 500 caracteres por nota. Apagar é definitivo.

## Orçamento IA
Widget da estante (adicione em Personalizar estante) que divide a porcentagem restante de cada IA pelos dias úteis até o reinício e mostra "Pode usar hoje" (sempre arredondado para baixo) e "Sobra no fim do dia". Botões **+1%** / **+5%** registram uso, ‹ › trocam de IA e **Abrir** abre a janela de edição (período, hora de reinício, dias sem uso, total, modo Consumido/Restante). Dados em `%LocalAppData%\DynamicIslandudgets.json`. Código: `Island.Core/Budgets` (cálculo e `BudgetBook`), `Island.Windows/Budgets` (JSON), `Island.App/Budgets` (janela) e `Views/Widgets/BudgetWidget`.

## Pomodoro com ciclos
No widget Pomodoro, ajuste a quantidade de pomodoros com **− / +** (1 a 24). **Play** com o foco intacto inicia o plano: foco → descanso → foco … → descanso. Pause mantém o plano e Reset o cancela. Os pomodoros e descansos são contados com o relógio do sistema, sem deriva.

O botão **···** abre o painel de sessão:
- **Objetivo:** opcional, salvo ao sair do campo ou fechar o painel; aparece no widget e na tela de retorno ao foco. O objetivo da sessão em andamento permanece até seu término.
- **Perfis:** Estudo (25/5), Leitura (50/10) e Trabalho (45/15) são os modelos iniciais. É possível criar, editar e excluir perfis, mantendo pelo menos um. **Salvar perfil** aplica nome, tempos, sons e avanço; escolher um perfil existente prepara a sessão, sem iniciá-la.
- **Avanço:** automático inicia a próxima etapa; manual mantém o ciclo aguardando **Iniciar**. A previsão manual mostra a duração das etapas, sem prometer um horário de término. Os ajustes ficam bloqueados durante uma sessão ativa ou aguardando a próxima etapa.

Nos últimos 30 segundos do foco, o widget mostra um realce âmbar e um lembrete para concluir o raciocínio. Com ele recolhido, a ilha mostra um aviso curto, sem som. O aviso aparece uma vez por foco, sem repetir ao pausar e retomar; se o PC voltar da suspensão após o foco já ter terminado, segue direto para o descanso.

A cada transição natural, não abre nenhuma janela em tela cheia: a ilha mostra apenas um aviso rápido e discreto na cápsula (por exemplo, "Hora do descanso") e, quando houver som habilitado, toca o som escolhido. No modo manual, somente **Iniciar** no widget avança o cronômetro. Em **Settings → Sons do Pomodoro**, escolha e ouça Sino suave, Piano, Digital ou Café separadamente para foco e descanso. O botão de som do widget continua silenciando os avisos automáticos.

A pílula **Pré** é um preparo para se organizar antes de estudar. Na janela de sessão (**⋯** acima do cronômetro), ajuste de 0 a 15 minutos; 0 desativa o preparo. Ela roda sozinha, fora do plano: ao terminar, a ilha avisa "Hora de estudar" e deixa o foco pronto para o Play.

Na mesma janela, ative o **descanso longo** se quiser e escolha a cada quantos focos ele acontece e sua duração. Ele começa desativado e substitui o descanso normal nos ciclos escolhidos. Durante uma sessão normal, o **⋯ ao lado do relógio de agendamento** permite acrescentar ou retirar 1 ou 5 minutos e pular a etapa; cancelar pelo botão X pede confirmação. Os controles continuam bloqueados durante uma sessão Angry.

O foco normal pode pausar por inatividade, com intervalo ajustável nessa janela; a opção começa ligada com 5 minutos. A tela bloqueada ou a suspensão também pausam o foco normal. Clique em Play para continuar. A sessão normal é salva periodicamente e ao sair; ao reabrir o app, escolha se deseja recuperá-la pausada. A sessão Angry mantém suas próprias regras e não é pausada por inatividade ou suspensão.

Para um cronômetro crescente, use **⋯ → Iniciar foco livre**. Ele não cria descansos; pause quando quiser e use **Encerrar e registrar foco livre** para salvar o tempo e consultar o total de hoje por perfil no mesmo menu. Os registros ficam em `%LocalAppData%\DynamicIsland\pomodoro-free-focus.json` e a sessão normal em `pomodoro-session.json`.

## Tarefas do foco
As tarefas do foco são criadas no widget **Tarefas do foco** (＋), no menu do botão direito da ilha (**Tarefas do foco**) ou em **⋯ → Criar ou editar tarefas…** no widget Pomodoro. Cada tarefa guarda um número previsto de pomodoros; a lista mostra o que está em aberto, o que foi concluído e quantos pomodoros cada uma já consumiu.

Uma tarefa é **vinculada ao pomodoro atual** (o que está rodando, pausado ou ainda por iniciar) pelo ícone de elo na lista, por um clique no widget ou em **⋯ → Vincular tarefa ao pomodoro**. Só uma tarefa fica vinculada por vez; vincular outra troca a anterior, que continua em aberto. A tarefa vinculada aparece no widget Pomodoro com o rótulo **TAREFA EM ANDAMENTO** e na cápsula recolhida como um pequeno ícone laranja.

Quando um foco termina com uma tarefa vinculada, o pomodoro é contado nela e o widget Pomodoro (e o widget Tarefas do foco) pergunta **“Você concluiu esta tarefa?”**:
- **Concluí** marca a tarefa como feita;
- **Ainda não** pergunta **“Jogar para o próximo pomodoro?”** — *Sim* mantém a tarefa vinculada (ela volta no próximo foco e conta outro pomodoro), *Não* a deixa em aberto sem vínculo.

A pergunta continua no widget Pomodoro (✓ conclui, → joga para o próximo pomodoro) e no widget Tarefas do foco até ser respondida. Focos pulados com **Pular etapa** não contam pomodoro nem perguntam. Os dados ficam em `%LocalAppData%\DynamicIsland\focus-tasks.json` (escrita atômica; arquivo corrompido vai para `.bad`).

## Pomodoro raivoso
A pílula **Angry** seleciona o modo; **Play** inicia uma sessão cujo plano não pode ser pausado, redefinido ou encurtado. No avanço manual, você inicia cada etapa pelo botão **Iniciar**. Durante o foco e o descanso, janelas de navegador cujo título mostra YouTube, X (Twitter), Instagram, Reddit ou conteúdo adulto (sites e termos pornográficos conhecidos) são minimizadas e aparece um aviso. No descanso, só X e Instagram abrem, e apenas no último minuto de um descanso cronometrado; YouTube, Reddit e conteúdo adulto continuam bloqueados até o fim. No avanço manual, esse minuto conta a partir do **Iniciar**: a espera parada não libera nada.
A frase longa em português, que não pode ser colada, só encerra a sessão durante um foco travado. No descanso, não é possível desativar o Angry; se o diálogo de desbloqueio estava aberto, ele fecha no início da pausa. A sessão termina pelo fim do plano ou pela frase digitada durante um foco travado; como a ilha não pode ser fechada pelo usuário, não há saída pelo menu que a contorne.

### Bloqueio do celular
Com **Block phone during Angry** ligado em Settings, o app Foco & Bem-Estar bloqueia o celular durante o foco e, em cada descanso cronometrado, até os últimos três minutos. O travamento de tela (overlay com a frase) só é aplicado no **S23 Ultra**; no **moto g(20)** ele nunca trava a tela — regra do produto implementada no app em `Schedule/ScreenLockDevicePolicy`. Em um descanso de cinco minutos, por exemplo, o celular libera três minutos antes do fim; descansos de três minutos ou menos ficam livres no celular. O conteúdo adulto continua bloqueado até o fim do descanso. No avanço manual, a contagem do bloqueio do descanso começa quando você clica em **Iniciar**; esperas sem cronômetro não contam. O app envia uma mensagem FCM ao iniciar cada foco e descanso, sem polling nem conexão persistente no celular.
- Sair do Angry antes da hora **não** libera o celular: ele só se libera digitando a frase no próprio aparelho, ou ao fim do tempo. Iniciar outro Angry com o celular ainda bloqueado só estende o bloqueio, nunca encurta.
- O bloqueio só é aplicado no celular com o **serviço de acessibilidade do Foco & Bem-Estar ligado** (Android → Acessibilidade → Apps instalados → Foco & Bem-Estar). Sem ele, o aparelho recebe e agenda o bloqueio, mas nada é aplicado — e a ilha ainda mostra "Celular bloqueado", porque o FCM só confirma o aceite da mensagem. No **Nível 2 (Reforçado)** o app também bloqueia Twitter/X, Instagram e Reddit; o conteúdo adulto vale em qualquer nível, mas igualmente depende da acessibilidade.
- **Modo seletivo (app do celular v1.6+):** o card *Bloqueio por horário* tem o interruptor **Modo seletivo**, ligado por padrão. Com ele o Angry **não trava a tela** do aparelho — a mensagem FCM chega e é registrada, mas o overlay não aparece. Twitter/X, Reddit e conteúdo adulto ficam bloqueados no celular 24 h por dia, independentes do Angry; o Instagram segue a regra de casa (bloqueado em casa, liberado fora). Desligar o interruptor devolve o bloqueio de tela cheia por foco, por nível.
- Sem internet, token vencido ou chave inválida, o Angry segue normal no PC e a ilha avisa "Celular não bloqueado". Falhas de rede são repetidas (5 s, 15 s, 45 s) enquanto restar tempo.
- Configuração única: crie um projeto Firebase, baixe a chave da service account e salve em `%LocalAppData%\DynamicIsland\fcm-service-account.json`. No app do celular, use **Renovar e copiar token do celular** (card Bloqueio por horário) e cole em Settings → Phone. O botão gera um token novo: um token restaurado de backup de outro aparelho (ou invalidado pelo FCM) continua guardado no celular e o PC passaria a enviar para um registro que não existe — se o bloqueio parar de chegar, renove e cole de novo. "Send 1-minute test block" confere tudo.
- A chave fica só nesse arquivo (nunca em `settings.json` nem nos logs).

Limites: a detecção é pelo **título da janela ou pelo título acessível da aba ativa** do navegador (Chrome, Edge, Firefox, Brave, Opera, Vivaldi...). Janelas nomeadas no Edge também são verificadas pelo título acessível. A leitura roda fora da interface; se o provedor de acessibilidade do navegador travar, essa leitura aguarda sua resposta, enquanto a ilha e a detecção pelo título normal continuam disponíveis. Nenhum outro app é minimizado, mesmo que o título cite YouTube, Reddit ou outro site bloqueado — inclusive janelas Electron/WebView2 (VS Code, Discord, OpenCode, Steam) que compartilham a classe de janela do Chromium: para processos desconhecidos com essa classe, só os metadados do executável (marca de navegador) confirmam um navegador. Navegadores portáteis renomeados ainda são reconhecidos pela classe (Gecko/IE) ou por esses metadados (Chromium); um portátil Chromium renomeado que tenha os metadados removidos pode escapar. Um site cujo título não cita o nome ainda pode escapar. Não é um bloqueio de rede: outros apps não são cobertos, e encerrar o processo no Gerenciador de Tarefas não é impedido.

## Modo ocioso
Com a cápsula recolhida e nada para mostrar, ela exibe o **clima** (temperatura em °C e chance de chuva) ou, se houver um pomodoro **agendado**, o horário em que ele começa. Prioridade do conteúdo: pomodoro rodando > música tocando (equalizador) > pomodoro agendado > clima. Quando o pomodoro roda, o contador de sempre continua. Desligue em Settings → **Clima e horário do pomodoro**.

- **Clima:** Open-Meteo, sem chave. A chance de chuva é a maior entre a hora atual e as duas seguintes. Com **Cidade do clima** vazia, a localização aproximada vem do IP (uma consulta a `ipwho.is`, guardada em `%LocalAppData%\DynamicIsland\weather.json`); com uma cidade, ela é buscada no geocoding do Open-Meteo.
- **Impacto:** não há timer nem consulta fora do ocioso. Enquanto ocioso, no máximo uma leitura a cada 30 min; se falhar, tenta de novo em 5 min. Ao sair do ocioso (pausa, tela cheia, música, pomodoro), o timer é cancelado. A última leitura fica no arquivo, então o app abre já mostrando algo, sem rede.
- **Sem rede:** a última leitura aparece esmaecida depois de 45 min e some depois de 3 h. Nenhum erro é mostrado na ilha.
- **Limites:** depende de internet. A localização por IP é aproximada e pode errar a cidade; ela também envia o IP ao ipwho.is. Uma cidade digitada errada não é encontrada, e o app tenta de novo a cada 5 min enquanto ocioso. A previsão usada é de hoje: perto da meia-noite a chance de chuva considera menos de três horas. Com a ilha encaixada na lateral, aparecem só a temperatura ou o horário. Um pomodoro pausado conta como em andamento, então o ocioso não aparece. Em `--demo` os dados são fixos, sem rede.

