using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Island.Core.Files;
using Button = System.Windows.Controls.Button;
using Point = System.Windows.Point;

namespace Island.App.Shell;

public partial class FileOrbitWindow : Window
{
    private readonly IReadOnlyList<string> _paths;
    private readonly bool _reduce;
    private FileAction? _selected;
    private CancellationTokenSource? _cancellation;
    private string _destination;
    private string? _results;
    private bool _closeAfterCancel;
    // Tag do setor radial que não é um FileAction do catálogo (enviar ao outro PC).
    private const string SendToPeerTag = "send-to-peer";
    public bool IsRunning => _cancellation is not null;
    public Point RevealOrigin { get; set; } = new(260, 260);
    public event Action<IReadOnlyList<string>>? StoreRequested;
    /// <summary>O usuário escolheu enviar os itens ao outro PC (setor "Enviar para outro PC").</summary>
    public event Action<IReadOnlyList<string>>? SendToPeerRequested;
    /// <summary>The exit motion started: the island behind the menu can fade back in while the menu fades out.</summary>
    public event Action? DismissStarted;

    public FileOrbitWindow(IReadOnlyList<string> paths, bool reduceAnimations)
    {
        InitializeComponent();
        _paths = paths; _reduce = reduceAnimations;
        _destination = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        DestinationLabel.Text = _destination;
        BatchLabel.Text = $"{paths.Count} {(paths.Count == 1 ? "item" : "itens")} · " + string.Join(", ", paths.Take(3).Select(Path.GetFileName));
        CenterCount.Text = paths.Count == 1 ? Path.GetFileName(paths[0]) : $"{paths.Count} itens · Escolha uma ação";
        string suggested = paths.Count == 1 ? Path.GetFileNameWithoutExtension(paths[0]) : "arquivos-" + DateTime.Now.ToString("yyyy-MM-dd");
        NameInput.Text = FileActionService.SafeName(suggested);
        BuildOrbit();
        InitializeSheet();
        CloseButton.Click += (_, _) => Close();
        OrbitCloseButton.Click += (_, _) => Close();
        OrbitTrayButton.Click += (_, _) => { StoreRequested?.Invoke(_paths); Close(); };
        AttachActionDrop(OrbitTrayButton, null);
        BackButton.Click += (_, _) => ShowActionList();
        RadialBackButton.Click += (_, _) => ShowOrbit();
        DestinationButton.Click += (_, _) => ChooseDestination();
        RunButton.Click += async (_, _) => await RunAction();
        CancelButton.Click += (_, _) => { _cancellation?.Cancel(); CancelButton.IsEnabled = false; StatusLabel.Text = "Cancelando…"; };
        OpenButton.Click += (_, _) => { if (_results is { } folder) OpenFolder(folder); };
        TrayButton.Click += (_, _) => { StoreRequested?.Invoke(_paths); Close(); };
        NameInput.TextChanged += (_, _) => UpdatePreview();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
        Closing += (_, e) =>
        {
            if (!IsRunning) { AnimateClose(e); return; }
            e.Cancel = true; _closeAfterCancel = true; _cancellation?.Cancel(); StatusLabel.Text = "Cancelando antes de fechar…";
        };
        Loaded += (_, _) => AnimateReveal();
        Deactivated += (_, _) => { if (!IsDragPreview && OrbitPanel.Visibility == Visibility.Visible && !IsRunning) Close(); };
    }

    private void BuildOrbit()
    {
        var actions = FileActionCatalog.For(_paths);
        // O setor extra "Enviar para outro PC" entra no total radial, mas não é um FileAction do catálogo.
        int total = actions.Count + 1;
        for (int i = 0; i < actions.Count; i++)
        {
            FileAction action = actions[i];
            var button = new RadialSectorButton { Tag = action, Width = 520, Height = 520,
                Sector = RadialSectorButton.CreateSector(i, total), Angle = i * 360d / total,
                Accent = AccentFor(action),
                ToolTip = FileActionCatalog.Label(action) + "\n" + Help(action), Style = (Style)FindResource("OrbitActionStyle") };
            button.Content = FileOrbitActionVisuals.Create(button, action);
            System.Windows.Automation.AutomationProperties.SetName(button, FileActionCatalog.Label(action));
            Canvas.SetLeft(button, 0); Canvas.SetTop(button, 0);
            button.Click += (_, _) => PickAction(button, action);
            AttachActionDrop(button, action);
            button.MouseEnter += (_, _) => Hover(button, true);
            button.MouseLeave += (_, _) => Hover(button, false);
            button.GotKeyboardFocus += (_, _) => Hover(button, true);
            button.LostKeyboardFocus += (_, _) => { if (!button.IsMouseOver) Hover(button, false); };
            OrbitCanvas.Children.Add(button);
        }

        var sendButton = new RadialSectorButton { Tag = SendToPeerTag, Width = 520, Height = 520,
            Sector = RadialSectorButton.CreateSector(actions.Count, total), Angle = actions.Count * 360d / total,
            Accent = System.Windows.Media.Color.FromRgb(0x63, 0xE6, 0xBE),
            ToolTip = "Enviar para o outro PC pelo Guardion Connect\nPastas vão compactadas em ZIP", Style = (Style)FindResource("OrbitActionStyle") };
        sendButton.Content = CreateSendToPeerVisual(sendButton);
        System.Windows.Automation.AutomationProperties.SetName(sendButton, "Enviar para outro PC");
        Canvas.SetLeft(sendButton, 0); Canvas.SetTop(sendButton, 0);
        sendButton.Click += (_, _) => { SendToPeerRequested?.Invoke(_paths); Close(); };
        AttachActionDrop(sendButton, null, () => { SendToPeerRequested?.Invoke(_paths); Close(); });
        sendButton.MouseEnter += (_, _) => HoverSendToPeer(sendButton, true);
        sendButton.MouseLeave += (_, _) => HoverSendToPeer(sendButton, false);
        sendButton.GotKeyboardFocus += (_, _) => HoverSendToPeer(sendButton, true);
        sendButton.LostKeyboardFocus += (_, _) => { if (!sendButton.IsMouseOver) HoverSendToPeer(sendButton, false); };
        OrbitCanvas.Children.Add(sendButton);
    }

    // Mesmo layout dos setores do catálogo (FileOrbitActionVisuals.Create): glifo + rótulo em duas linhas,
    // sem um FileAction próprio — por isso o conteúdo é montado aqui.
    private static FrameworkElement CreateSendToPeerVisual(RadialSectorButton button)
    {
        var content = new Canvas { Width = 520, Height = 520, IsHitTestVisible = false };
        NameScope.SetNameScope(content, new NameScope());
        var shape = new System.Windows.Shapes.Path
        {
            Name = "SectorShape", Data = button.Sector, Fill = new SolidColorBrush(System.Windows.Media.Color.FromRgb(25, 27, 32)),
            Stroke = new SolidColorBrush(System.Windows.Media.Color.FromRgb(25, 27, 32)), StrokeThickness = 10,
            StrokeLineJoin = PenLineJoin.Round
        };
        content.RegisterName("SectorShape", shape); content.Children.Add(shape);
        var icon = new System.Windows.Shapes.Path
        {
            Name = "ActionGlyph", Data = Geometry.Parse("M21,3 L10,14 M21,3 L14,21 L11,14 L3,11 Z"), Width = 31.2, Height = 31.2,
            Stretch = Stretch.Uniform, StrokeThickness = 1.65, StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
            RenderTransformOrigin = new Point(.5, .5)
        };
        icon.SetBinding(System.Windows.Shapes.Path.StrokeProperty, new System.Windows.Data.Binding("Foreground") { Source = button });
        content.RegisterName("ActionGlyph", icon);
        var position = RadialSectorButton.Polar(button.Angle, 164);
        Canvas.SetLeft(icon, position.X - 15.6); Canvas.SetTop(icon, position.Y - 15.6); content.Children.Add(icon);
        var label = new TextBlock
        {
            Name = "ActionLabel", Text = "Enviar para\notro PC", FontSize = 16, FontWeight = FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center, Width = 130, Height = 50
        };
        label.SetBinding(TextBlock.ForegroundProperty, new System.Windows.Data.Binding("Foreground") { Source = button });
        var caption = RadialSectorButton.Polar(button.Angle, 206);
        if (Math.Abs(Math.Sin(button.Angle * Math.PI / 180)) > .9)
            caption = new Point(position.X, position.Y + 36);
        Canvas.SetLeft(label, caption.X - 65); Canvas.SetTop(label, caption.Y - 25);
        content.RegisterName("ActionLabel", label); content.Children.Add(label);
        return content;
    }

    // Hover próprio do setor de envio: o Hover() do radial só conhece FileAction do catálogo.
    private void HoverSendToPeer(RadialSectorButton button, bool on)
    {
        if (_closingAnimation) return;
        if (button.Content is FrameworkElement content && content.FindName("SectorShape") is System.Windows.Shapes.Path shape)
        {
            var color = on ? button.Accent : System.Windows.Media.Color.FromRgb(25, 27, 32);
            shape.Fill = shape.Stroke = new SolidColorBrush(color);
        }
        if (on)
        {
            HubTitle.Text = "Enviar"; HubDetail.Text = "para o outro PC";
            HubRing.Stroke = new SolidColorBrush(button.Accent);
            button.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(11, 12, 16));
            HintText.Text = "↓   Enviar para outro PC";
            HintPill.BorderBrush = new SolidColorBrush(button.Accent);
            AnimateHint(true);
        }
        else { button.ClearValue(System.Windows.Controls.Control.ForegroundProperty); ResetHub(); }
    }

    private void SetDetailsPresentation(bool details)
    {
        bool entering = details && _radialBounds is null;
        ResizePresentation(details);
        SheetCloseButton.Visibility = details ? Visibility.Visible : Visibility.Collapsed;
        Shell.Background = details ? new LinearGradientBrush(System.Windows.Media.Color.FromRgb(24, 26, 42), System.Windows.Media.Color.FromRgb(13, 14, 20), 65) : null;
        Shell.BorderThickness = new Thickness(details ? 1 : 0);
        Shell.Margin = new Thickness(details ? 8 : 0);
        SheetGrid.Margin = details ? new Thickness(22, 24, 22, 22) : new Thickness(0);
        Header.Visibility = FooterPanel.Visibility = details ? Visibility.Visible : Visibility.Collapsed;
        if (entering && !_reduce)
        {
            Shell.RenderTransformOrigin = new Point(.5, 0);
            var scale = new ScaleTransform(); Shell.RenderTransform = scale;
            var ease = new BackEase { Amplitude = .4, EasingMode = EasingMode.EaseOut };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(.4, 1, TimeSpan.FromMilliseconds(700)) { EasingFunction = ease });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(.08, 1, TimeSpan.FromMilliseconds(700)) { EasingFunction = ease });
        }
        else if (!details) Shell.RenderTransform = Transform.Identity;
    }

    private static string Help(FileAction action) => action switch
    {
        FileAction.Rename => "Cria cópias com nomes por data, sequência ou conteúdo de TXT, MD, CSV, JSON e LOG. Outros formatos usam o nome original em {content}.",
        FileAction.Duplicates => "Compara SHA-256 e, opcionalmente, aparência de imagens. Gera um relatório local; não apaga arquivos.",
        FileAction.Package => "Cria um ZIP pronto para compartilhar, mantendo a estrutura das pastas.",
        FileAction.Index => "Gera um índice HTML com nomes, caminhos, tamanhos, datas e miniaturas incorporadas das imagens.",
        FileAction.ContactSheet => "Organiza 12 imagens por página em um PDF A4, pronto para visualizar ou imprimir.",
        FileAction.Images => "Converte PNG, JPG, WebP e HEIC/HEIF para PNG, JPG ou WebP; limita a largura e ajusta a qualidade. O conversor de imagens já está incluído no aplicativo.",
        FileAction.ImagesPdf => "Uma imagem por página, na ordem do lote. Gera um PDF para compartilhar.",
        FileAction.OfficePdf => "Converte DOCX, PPTX e XLSX usando LibreOffice. Fontes e layout dependem da instalação local.",
        FileAction.MergePdf => "Junta as páginas na ordem exibida abaixo. PDFs protegidos podem exigir desbloqueio prévio.",
        FileAction.SplitPdf => "Cria um PDF separado para cada página de cada documento.",
        FileAction.CompressPdf => "Otimiza e reamostra imagens com Ghostscript. O ganho depende do PDF e pode haver perda visual.",
        FileAction.Video => "Converte e comprime MP4, MOV ou WebM, extrai MP3 e cria GIF ou prévia JPG. Use início e duração para delimitar o trecho.",
        FileAction.Audio => "Converte e comprime MP3, WAV, M4A e OGG. Para cortar, informe início e duração em segundos.",
        FileAction.Extract => "Extrai cada ZIP em sua própria pasta. Limite por arquivo: 20.000 entradas e 10 GB descompactados.",
        FileAction.CsvToXlsx => "Transforma CSV separado por vírgulas em planilha XLSX, preservando os valores como texto.",
        _ => "Converte um array JSON de objetos em CSV. Une as colunas; objetos aninhados permanecem como JSON nas células."
    };

    private void ShowOrbit()
    {
        if (IsRunning) return;
        _selected = null;
        ActionListPanel.Visibility = ResultPanel.Visibility = DoneButton.Visibility = Visibility.Collapsed;
        SetDetailsPresentation(false);
        OrbitPanel.Visibility = Visibility.Visible;
        OptionsPanel.Visibility = DestinationPanel.Visibility = RunButton.Visibility = OpenButton.Visibility = Visibility.Collapsed;
        TrayButton.Visibility = Visibility.Visible;
        StatusLabel.Text = "Os originais ficam intactos. Você escolhe onde salvar.";
        AnimateOrbit();
    }

    private void SelectAction(FileAction action)
    {
        _selected = action;
        ActionListPanel.Visibility = ResultPanel.Visibility = DoneButton.Visibility = Visibility.Collapsed;
        SetDetailsPresentation(true);
        Header.Visibility = Visibility.Collapsed;
        SetAccent(action);
        ActionChip.Background = new SolidColorBrush(AccentFor(action));
        ActionIcon.Data = Geometry.Parse(FileOrbitActionVisuals.GeometryFor(action));
        OrbitPanel.Visibility = Visibility.Collapsed;
        OptionsPanel.Visibility = DestinationPanel.Visibility = RunButton.Visibility = Visibility.Visible;
        TrayButton.Visibility = OpenButton.Visibility = Visibility.Collapsed;
        ActionTitle.Text = FileActionCatalog.Label(action); ActionHelp.Text = Help(action);
        NameOptions.Visibility = action is FileAction.Rename or FileAction.Package ? Visibility.Visible : Visibility.Collapsed;
        NameLabel.Text = action == FileAction.Rename ? "Modelo dos nomes das cópias" : "Nome do pacote";
        RenameHelp.Visibility = action == FileAction.Rename ? Visibility.Visible : Visibility.Collapsed;
        if (action == FileAction.Rename) NameInput.Text = "{name}_{n:000}";
        else NameInput.Text = FileActionService.SafeName(_paths.Count == 1 ? Path.GetFileNameWithoutExtension(_paths[0]) : "arquivos-" + DateTime.Now.ToString("yyyy-MM-dd"));
        bool media = action is FileAction.Images or FileAction.Video or FileAction.Audio;
        FormatOptions.Visibility = media ? Visibility.Visible : Visibility.Collapsed;
        MediaOptions.Visibility = media || action is FileAction.ImagesPdf or FileAction.ContactSheet ? Visibility.Visible : Visibility.Collapsed;
        WidthField.Visibility = action == FileAction.Audio ? Visibility.Collapsed : Visibility.Visible;
        ImageWidthColumn.Width = action == FileAction.Audio ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        TrimOptions.Visibility = action is FileAction.Video or FileAction.Audio ? Visibility.Visible : Visibility.Collapsed;
        SimilarInput.Visibility = action == FileAction.Duplicates ? Visibility.Visible : Visibility.Collapsed;
        FormatInput.ItemsSource = action switch
        {
            FileAction.Video => new[] { "mp4", "mov", "webm", "mp3", "gif", "jpg" },
            FileAction.Audio => new[] { "mp3", "wav", "m4a", "ogg" },
            _ => new[] { "jpg", "png", "webp" }
        };
        FormatInput.SelectedIndex = 0;
        BuildFormatSegments();
        string? missing = FileTools.MissingFor(action);
        RunButton.IsEnabled = missing is null;
        StatusLabel.Text = missing ?? "Pronto. Os resultados serão salvos em uma pasta nova.";
        UpdatePreview();
        AnimateSheet(OptionsPanel);

    }

    private void UpdatePreview()
    {
        if (_selected is null) return;
        try
        {
            InputPreview.Text = string.Join("\n", _paths.Take(4).Select((p, i) => _selected == FileAction.Rename && File.Exists(p)
                ? Path.GetFileName(p) + "  →  " + FileActionService.RenamePreview(p, i + 1, NameInput.Text) : p))
                + (_paths.Count > 4 ? $"\n+ {_paths.Count - 4} itens" : "");
        }
        catch (IOException ex)
        {
            Serilog.Log.Warning(ex, "File orbit preview failed for {Action}", _selected);
            InputPreview.Text = DescribeFileError(ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            Serilog.Log.Warning(ex, "File orbit preview was denied for {Action}", _selected);
            InputPreview.Text = DescribeFileError(ex);
        }
    }

    private void ChooseDestination()
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Escolha onde criar a pasta de resultados", InitialDirectory = _destination };
        if (dialog.ShowDialog(this) == true) { _destination = dialog.FolderName; DestinationLabel.Text = _destination; }
    }

    private async Task RunAction()
    {
        if (_selected is not { } action || IsRunning) return;
        FileActionOptions options;
        try
        {
            int ParseInt(string text, int min, int max)
            {
                if (!int.TryParse(text, out int value) || value < min || value > max) throw new FormatException($"Informe um número inteiro entre {min} e {max}.");
                return value;
            }
            double ParseSeconds(string text)
            {
                if (!double.TryParse(text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || !double.IsFinite(value) || value < 0)
                    throw new FormatException("Início e duração devem ser números maiores ou iguais a zero.");
                return value;
            }
            options = new FileActionOptions
            {
                Name = NameInput.Text, RenamePattern = NameInput.Text, Format = FormatInput.SelectedItem as string ?? "jpg",
                MaxWidth = MediaOptions.Visibility == Visibility.Visible && WidthField.Visibility == Visibility.Visible ? ParseInt(WidthInput.Text, 16, 8192) : 1920,
                Quality = MediaOptions.Visibility == Visibility.Visible ? ParseInt(QualityInput.Text, 10, 100) : 80,
                StartSeconds = TrimOptions.Visibility == Visibility.Visible ? ParseSeconds(StartInput.Text) : 0,
                DurationSeconds = TrimOptions.Visibility == Visibility.Visible ? ParseSeconds(DurationInput.Text) : 0, FindSimilar = SimilarInput.IsChecked == true
            };
            if (action is FileAction.Rename or FileAction.Package && string.IsNullOrWhiteSpace(NameInput.Text)) throw new FormatException("Informe um nome ou modelo.");
        }
        catch (FormatException ex) { StatusLabel.Text = ex.Message; return; }
        string output = FileActionService.UniquePath(_destination, "Island-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        _cancellation = new CancellationTokenSource();
        OptionsPanel.IsEnabled = DestinationPanel.IsEnabled = RunButton.IsEnabled = false;
        WorkProgress.Visibility = CancelButton.Visibility = Visibility.Visible;
        ShowWork();
        CancelButton.IsEnabled = true; OpenButton.Visibility = Visibility.Collapsed;
        try
        {
            await new FileActionService().RunAsync(action, _paths, output, options,
                new Progress<string>(text => { StatusLabel.Text = text; ResultDetail.Text = text; }), _cancellation.Token);
            _results = output;
            StatusLabel.Text = "Concluído · " + output;
            OpenButton.Visibility = Visibility.Visible;
            FinishWork("Concluído", "✓", "Os resultados foram salvos em uma pasta nova.\n" + output);
        }
        catch (OperationCanceledException)
        {
            StatusLabel.Text = "Cancelado. Os arquivos incompletos deste lote foram descartados.";
            FinishWork("Operação cancelada", "−", StatusLabel.Text);
            if (Directory.Exists(output)) { _results = output; OpenButton.Visibility = Visibility.Visible; }
        }
        catch (Exception ex)
        {
            Serilog.Log.Error(ex, "File orbit action {Action} failed", action);
            string message = DescribeFileError(ex);
            StatusLabel.Text = "Não foi possível concluir: " + message;
            FinishWork("Não foi possível concluir", "!", message);
            if (Directory.Exists(output)) { _results = output; OpenButton.Visibility = Visibility.Visible; }
        }
        finally
        {
            _cancellation.Dispose(); _cancellation = null;
            OptionsPanel.IsEnabled = DestinationPanel.IsEnabled = RunButton.IsEnabled = true;
            WorkProgress.Visibility = CancelButton.Visibility = Visibility.Collapsed;
            RunButton.Visibility = DestinationPanel.Visibility = Visibility.Collapsed;
            if (_closeAfterCancel) Close();
        }
    }

    private void OpenFolder(string folder)
    {
        try { Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true }); }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Could not open file orbit result folder {Folder}", folder);
            StatusLabel.Text = "Não foi possível abrir a pasta: " + DescribeFileError(ex);
        }
    }

    /// <summary>Actionable pt-BR message for a file-system failure; the technical detail stays in the log.</summary>
    private static string DescribeFileError(Exception ex) => ex switch
    {
        UnauthorizedAccessException => "Sem permissão para acessar esse arquivo ou pasta. Escolha outro local ou ajuste as permissões.",
        DirectoryNotFoundException or FileNotFoundException => "O arquivo ou a pasta não foi encontrado. Ele pode ter sido movido ou excluído.",
        PathTooLongException => "O caminho é longo demais. Use uma pasta com um caminho mais curto.",
        IOException io when IsSharingViolation(io) => "O arquivo está em uso por outro aplicativo. Feche-o e tente de novo.",
        IOException => "Não foi possível ler ou gravar o arquivo. Verifique se ele está em uso e se há espaço em disco.",
        ArgumentException or NotSupportedException => "O caminho ou nome informado não é válido. Ajuste e tente de novo.",
        _ => "Ocorreu um erro inesperado. Tente de novo ou escolha outro local."
    };

    private static bool IsSharingViolation(IOException ex) => (ex.HResult & 0xFFFF) is 32 or 33;
}
