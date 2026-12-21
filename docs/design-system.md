# Design system

Guia curto dos tokens e padrões visuais do `Island.App`. A fonte da verdade é
`src/Island.App/Styles/Tokens.xaml` (mesclado por `Styles/Colors.xaml`) e os estilos de
componente em `Styles/Controls.xaml` / `Styles/Typography.xaml`. Este documento descreve o
que existe hoje no código — se divergir, prevalece o XAML.

## Princípios

1. **Tokens semânticos primeiro.** Janelas e widgets referenciam `{StaticResource ...}` para
   cor, raio, fonte e papel tipográfico. Paleta nova não nasce dentro de janela: primeiro
   vira token em `Tokens.xaml`.
2. **Escuro por padrão.** Superfícies quase pretas, texto claro e um único acento por
   contexto. Exceções (Notes, Pomodoro Session, File Orbit, Budget) são **sub-temas**
   nomeados, também declarados centralmente.
3. **Contraste AA em texto pequeno.** Texto de 10–11,5 DIP precisa de ≥ 4,5:1 sobre o
   fundo real. Os pares corrigidos no achado #13 (`TextTertiary/TextMuted #8E8E93` e
   `NotesFaintBrush #8892A1`) não devem escurecer.
4. **Raio tem escala.** Casca de janela, cartão, controle e pílula têm papéis distintos
   (tabela abaixo); não invente um número novo por tela.
5. **Hierarquia por papéis tipográficos.** Display/Título/Heading/Body/Caption/Micro/Mono
   em vez de `FontFamily`/`FontSize` soltos na janela.
6. **Pontual é exceção justificada.** Cores de ícone/estado de um widget específico podem
   ficar inline quando não há reuso; o grosso da paleta, raios de casca/cartão e fontes
   deve usar token.

## Cores

### Núcleo semântico (tema escuro padrão)

Usado pela ilha, pelos widgets, menus, `SettingsWindow`, `GameNotesWindow`,
`QuickCaptureWindow` e janelas de agenda/tarefas.

| Token | Valor | Uso pretendido | Contraste / nota |
|---|---|---|---|
| `SurfaceBrush` | `#161616` | fundo de cartão de widget / casca de captura | base dos textos |
| `SurfaceRaisedBrush` | `#1C1C1E` | menu, cartão de settings, tile da shelf, placeholder de arte | — |
| `SurfaceControlBrush` | `#2C2C2E` | botões, inputs, hover de item | — |
| `BorderBrush` | `#303033` | contorno de 1 DIP em cartões/janelas | — |
| `DividerBrush` | `#3A3A3C` | divisores, trilho de slider/progresso | — |
| `WindowBackgroundBrush` | `#121212` | fundo opaco de `SettingsWindow` | — |
| `TextPrimaryBrush` | `#FFFFFF` | texto principal | 18,1:1 em `#161616` · 16,7:1 em `#1C1C1E` |
| `TextStrongBrush` | `#F5F5F7` | rótulo forte em cartão de widget | 16,6:1 em `#161616` |
| `TextSecondaryBrush` | `#A1A1A6` | texto secundário/ícone inativo | 7,0:1 em `#161616` · 6,5:1 em `#1C1C1E` |
| `TextMutedBrush` / `TextTertiaryBrush` | `#8E8E93` | rótulo de 10–11 DIP, metadados, placeholder | 5,6:1 em `#161616` · 5,1:1 em `#1C1C1E` |
| `AccentBrush` / `AccentBlueBrush` | `#0A84FF` | ação primária, foco, seleção | — |
| `AccentSoftBrush` | `#330A84FF` | fundo de item selecionado | — |
| `AccentOrangeBrush` / `WarningBrush` | `#FF9F0A` | atenção, foco/Pomodoro | — |
| `AccentOrangeSoftBrush` | `#33FF9F0A` | fundo suave laranja | — |
| `AccentGreenBrush` / `SuccessBrush` | `#30D158` | sucesso/concluído | — |
| `MutedRedBrush` / `ErrorBrush` | `#FF453A` | erro/perigo | — |
| `AccentRedTintBrush` | `#33FF453A` | fundo suave vermelho | — |
| `ErrorTextBrush` | `#FFD4D7` | texto em banner de erro | alto contraste sobre `ErrorSoftBrush` |
| `ErrorSoftBrush` | `#352327` | fundo de banner de erro | — |
| `WarningTextBrush` | `#F5C451` | aviso/estrela/estado pendente | 10,2:1 em `#1C1C1E` |
| `AccentInkBrush` | `#0B1B2B` | tinta escura sobre preenchimento azul claro | usado no botão Salvar da captura |
| `WarmStatusTextBrush` | `#C5AB88` | texto de status em rodapés de agenda/agendamento | — |
| `AccentTealBrush` / `AccentRedSoftBrush` / `AccentPinkBrush` | `#34D399` / `#F87171` / `#FF9FB2` | ícones de ações do menu de contexto / calendário | — |

Legado mantido em `Colors.xaml` (mesmos valores, aliases para código/XAML antigo):
`IslandBlackBrush #000000`, `IslandOutlineBrush #33FFFFFF`, `VolumeTrackBrush #1E3D29`,
`WaveBrush #C7A4FF`, `ProgressTrackBrush #3A3A3C`, `ArtPlaceholderBrush #1C1C1E`,
`ShelfTileBrush #1C1C1E`, `ShelfButtonBrush #2C2C2E`, `MenuBackgroundBrush #1C1C1E`,
`MenuHoverBrush #2C2C2E`, `MenuSeparatorBrush #3A3A3C`. Não criar novos usos diretos sem
motivo; prefira os tokens semânticos.

### Sub-tema Quick Notes (`QuickNotesWindow`, `QuickCaptureWindow`, widgets de notas)

Paleta azul-ardósia centralizada em `Tokens.xaml` com prefixo `Notes*`:

| Token | Valor | Uso |
|---|---|---|
| `NotesSurfaceBrush` / `NotesRaisedBrush` | `#171B23` / `#202630` | fundo da janela / controles |
| `NotesBorderBrush` | `#2A3240` | borda de painéis e cartões |
| `NotesTextBrush` | `#F4F6FA` | texto principal |
| `NotesMutedBrush` | `#929CAA` | texto secundário (6,2:1 em `#171B23`) |
| `NotesFaintBrush` | `#8892A1` | placeholder/metadados (5,5:1 em `#171B23`) |
| `NotesAccentBrush` | `#65B6FF` | acento de nota/salvamento |
| `NotesErrorBrush` / `NotesGoldBrush` / `NotesSuccessBrush` | `#FF8B8B` / `#F5C451` / `#69C98E` | estados de salvamento |
| `NotesHoverBrush`, `NotesGhostHoverBrush`, `NotesNavHoverBrush`, `NotesNavActiveBrush`, `NotesItemHoverBrush`, `NotesItemSelectedBrush`, `NotesItemSelectedBorderBrush`, `NotesAccentSoftBrush` | ver `Tokens.xaml` | hovers/seleções da lista, abas e ícones |
| `NotesDraftBrush/Border`, `NotesTrashSoftBrush/Border`, `NotesErrorSoftBorderBrush`, `NotesChecklistBrush`, `NotesSelectionBrush`, `NotesScrollThumbBrush/Hover`, `NotesCheckBorderBrush`, `NotesCheckTickBrush`, `NotesShadowBrush`, `NotesPrimaryButton*`, `NotesHotkeyErrorBrush` | ver `Tokens.xaml` | componentes específicos preservados do visual original |

### Sub-tema Pomodoro Session (`PomodoroSessionWindow`)

Paleta carvão quente + âmbar, centralizada com prefixo `Session*`: `SessionBackgroundBrush
#111215`, `SessionSurfaceBrush #1D1F24`, `SessionRaisedBrush #24262C`,
`SessionControlBrush #292B32`, `SessionBorderBrush #34363E`, `SessionDividerBrush #2C2E35`,
`SessionTextBrush #F3F3F5`, `SessionMutedBrush #9A9CA5` (6,8:1 no fundo),
`SessionFaintBrush #8A8E99` (5,7:1), `SessionAccentBrush #E9B36B`,
`SessionAccentHoverBrush #DFA75F`, `SessionCaretBrush #FFBC67`, `SessionHeadingBrush
#D6A76A`, `SessionAccentTextBrush #191715`, `SessionFocusRingBrush #615038`,
`SessionTrackBrush #373A43`, `SessionThumbBrush #454853`, `SessionKnobBrush #D4D6DD`,
`SessionDangerTextBrush #AE9292`, `SessionStatusBrush #C5AB88` e afins.

### Sub-tema File Orbit (`FileOrbitWindow`, fonte Sora)

Prefixo `Orbit*`: `OrbitAccent #7C8CFF` (sobrescrito por ação em runtime via
`Resources["OrbitAccent"]`), `OrbitAccentBorderBrush #607C8CFF`, `OrbitSurfaceBrush
#191B25`, `OrbitSurfaceAltBrush #191B20`, `OrbitBorderBrush #333747`,
`OrbitBorderStrongBrush #30323F`, `OrbitTextBrush #EEF0FA`, `OrbitMutedBrush #8A90A8`
(5,4:1 em `#191B25`), `OrbitHoverBrush #282C43`, `OrbitPressedBrush #39416B`,
`OrbitPreviewBrush #0AFFFFFF`, `OrbitPreviewCardBrush #252838`, `OrbitInkBrush #0B0C10`,
entre outros. `OrbitFontFamily` carrega o Sora embutido (`Assets/Fonts`).

### Sub-tema Budget (`Budgets/Theme/Colors.xaml`)

A janela de orçamento mantém sua própria paleta dark-teal em `Budgets/Theme/Colors.xaml`
(`Budget.Bg #0B0D10`, `Budget.Surface #14171C`, `Budget.SurfaceHi #1B2027`, `Budget.Border
#1F242B`, `Budget.Text #F3F5F7`, `Budget.TextMuted #8A94A3`, `Budget.Accent #22C55E`,
`Budget.AccentHover #4ADE80`, `Budget.AccentEnd #14B8A6`, `Budget.AccentSoft #2622C55E`,
`Budget.Warn #F59E0B`). Tipografia e raios de `Budgets/Theme/Styles.xaml` já usam os tokens
globais; a paleta pode ser migrada para `Tokens.xaml` numa próxima passada sem mudar os
valores.

## Raios

Definidos como recursos `CornerRadius` em `Tokens.xaml`; use em `Border.CornerRadius` e
templates (`CornerRadius="{StaticResource Radius...}"`).

| Token | Valor (DIP) | Uso |
|---|---|---|
| `RadiusXs` | 4 | barras finas, thumbs de scrollbar, acentos |
| `RadiusSm` | 8 | inputs, botões pequenos, itens de menu, chips |
| `RadiusMd` | 12 | botões padrão, cartões internos, popovers, diálogos |
| `RadiusLg` | 16 | cartões e painéis (sidebar/editor de notas, cards de widget) |
| `RadiusXl` | 20 | cascas grandes (`QuickNotesWindow`, `QuickCaptureWindow`) |
| `RadiusXxl` | 32 | casca radial do `FileOrbitWindow` |
| `RadiusPill` | 999 | pílulas, switches, trilhos finos e controles circulares |
| `RadiusIsland` | 18 | cápsula compacta da ilha (espelha o raio inicial em `IslandTransitions`) |

Valores `0` (canto reto proposital, ex.: `WindowChrome`) e micro-raios de geometria/ícone
(ex.: barra de 3 px com raio 2, discos de 22 px com metade da altura em widgets) podem
permanecer pontuais.

## Tipografia

### Fontes

| Token | Família | Uso |
|---|---|---|
| `IslandFontFamily` | `Segoe UI Variable Display, Segoe UI` | ilha, números/títulos de destaque e widgets |
| `IslandTextFontFamily` | `Segoe UI Variable Text, Segoe UI` | janelas, formulários e textos corridos |
| `IslandMonoFontFamily` | `Cascadia Mono, Consolas` | valores técnicos (atalhos/diagnóstico) |
| `OrbitFontFamily` | `/DynamicIsland;component/Assets/Fonts/#Sora` | apenas o radial File Orbit |

### Escala e papéis (`Typography.xaml`)

| Papel / estilo | Tamanho (DIP) | Peso | Cor padrão | Uso |
|---|---|---|---|---|
| `DisplayTextStyle` / `FontSizeDisplay` | 28 | SemiBold | `TextPrimaryBrush` | título de herói (ex.: “Seu próximo foco”) |
| `ScreenTitleTextStyle` / `FontSizeTitle` | 22 | SemiBold | `TextPrimaryBrush` | título de janela/tela (Settings) |
| `HeadingTextStyle` / `FontSizeHeading` | 14 | SemiBold | `TextPrimaryBrush` | título de seção/cartão |
| `BodyTextStyle` / `FontSizeBody` | 13 | Normal | `TextPrimaryBrush` | corpo padrão de formulário |
| `FontSizeSubtitle` | 12 | — | — | subtítulo/descrição curta |
| `CaptionTextStyle` / `FontSizeCaption` | 11 | Normal | `TextSecondaryBrush` | legenda, ajuda, status |
| `MicroTextStyle` / `FontSizeMicro` | 10 | Normal | `TextMutedBrush` | metadados/rótulos mínimos (≥ 4,5:1) |
| `MonoTextStyle` | 11 | Normal | `TextPrimaryBrush` | atalhos/valores técnicos |

Estilos específicos da ilha/widgets continuam disponíveis: `TitleTextStyle`,
`ArtistTextStyle`, `LabelTextStyle`, `ValueTextStyle`, `CompactTimerTextStyle`,
`TileCaptionTextStyle`.

## Espaçamento

Ainda não há tokens de espaçamento dedicados. A convenção usada nas janelas é múltiplos de
4 DIP: `4` (micro), `8` (entre controles), `12` (entre linhas), `16` (padding de cartão),
`20–24` (margem de janela), `28` (respiro de cabeçalho). Padding de cartão costuma ser
`20` e o raio correspondente `RadiusLg`.

## Componentes

- **Botões primitivos**
  - `controls:IconButton` (`Styles/Controls.xaml`): ícone em caixa 24×24, `IsOutline` para
    traço 1,8, foco por `IsKeyboardFocused`, press spring em código.
  - `Widgets/ShelfButton`: superfície arredondada com `Background`/`CornerRadius` do
    Border; usado nos widgets com `SurfaceControlBrush`/`SurfaceRaisedBrush` e pílulas.
  - Botões de janela: `SettingsButton` (Settings), `NotesButton`/`NotesGhostButton`/
    `NotesPrimaryButton` (Notas), `OrbitActionStyle`/botão padrão (File Orbit),
    `Budget.PrimaryButton`/`GhostButton`/`IconButton`/`Chip` (Budget), `ActionButtonStyle`
    (agenda/agendamento). Todos leem tokens de cor/raio/fonte.
- **Ícones**: `StreamGeometry` em `Styles/Controls.xaml` (transporte preenchido; utilitários
  com traço 1,8) e `Styles/WidgetIcons.xaml`.
- **Superfícies de janela**: `QuickNotesWindow` usa casca `RadiusXl` + cartões `RadiusLg`;
  `QuickCaptureWindow` casca `RadiusXl`; `FileOrbitWindow` casca `RadiusXxl`; janelas de
  diálogo (`Settings`, `Budget`, `Schedule`, `Calendar`, `Tasks`, `Unlock`, `GameNotes`)
  usam `SurfaceRaisedBrush`/`MenuBackgroundBrush` + `RadiusMd`.
- **Campo/slider/switch**: estilos locais das janelas (Settings, Session, Notes, Orbit)
  usam tokens do respectivo sub-tema para trilho, borda, foco e knob.

## Como adicionar um token

1. Abra `src/Island.App/Styles/Tokens.xaml` e escolha o grupo certo (núcleo, sub-tema,
   raio, tipografia).
2. Dê um nome semântico (`Surface...`, `Text...`, `Accent...`, `Radius...`, `FontSize...`)
   e comente o valor, o uso pretendido e, se for texto pequeno, o contraste sobre o fundo
   real.
3. Se for cor, prefira `<SolidColorBrush x:Key="...">`; evite duplicar um valor que já tenha
   token equivalente. Para manter compatibilidade com XAML/código existente, adicione um
   alias em `Colors.xaml` em vez de renomear de uma vez.
4. Migre os consumidores para `{StaticResource ...}` (ou `{DynamicResource ...}` quando o
   valor muda em runtime, como `OrbitAccent`).
5. Valide com `dotnet build src/Island.App/Island.App.csproj -c Debug` e, se tocar em
   apresentação, rode `tests/Island.App.Tests` (aponte `TEMP`/`TMP` para
   `release-out\test-temp` no sandbox).
6. Atualize as tabelas deste documento se o token for relevante para quem for usar.
