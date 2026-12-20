using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LtsParticionadorWin.Core;

namespace LtsParticionadorWin.App;

public sealed record NewVolumeRequest(
    long RegionStartLba,
    long MaxSectors,
    long SizeBytes,
    FileSystemKind FileSystem,
    string Label,
    LetterMode LetterMode,
    char? Letter,
    bool QuickFormat);

public sealed record FormatRequest(FileSystemKind FileSystem, string Label, bool Quick);

public sealed record LetterRequest(char? Letter);

internal static class Dialogs
{
    private static T Res<T>(string key) where T : class => (T)Application.Current.FindResource(key);
    private static Brush TextBrush => Res<Brush>("TextPrimary");
    private static Brush SecondaryBrush => Res<Brush>("TextSecondary");
    private static Brush CardBrush => Res<Brush>("CardBackground");
    private static Brush CardBorderBrush => Res<Brush>("CardBorder");

    private sealed record Choice<T>(T Value, string Text)
    {
        public override string ToString() => Text;
    }

    // ------------------------------------------------------------------ infraestrutura

    private static Window MakeWindow(Window owner, string title, string heading, string? description, double width, out StackPanel body, out TextBlock error)
    {
        var window = new Window
        {
            Owner = owner,
            Title = title,
            Width = width,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Background = Res<Brush>("WindowBackground"),
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 13,
            UseLayoutRounding = true,
            SnapsToDevicePixels = true,
        };
        window.SourceInitialized += (_, _) => ThemeManager.ApplyWindowChrome(window);

        var root = new StackPanel { Margin = new Thickness(22, 18, 22, 18) };
        root.Children.Add(new TextBlock
        {
            Text = heading,
            FontSize = 17,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextBrush,
            Margin = new Thickness(0, 0, 0, 6),
        });
        if (!string.IsNullOrWhiteSpace(description))
        {
            root.Children.Add(new TextBlock
            {
                Text = description,
                FontSize = 12.5,
                Foreground = SecondaryBrush,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 14),
            });
        }

        body = new StackPanel();
        root.Children.Add(body);

        error = new TextBlock { Style = Res<Style>("ErrorText"), Margin = new Thickness(0, 4, 0, 0), Visibility = Visibility.Collapsed };
        root.Children.Add(error);

        window.Content = root;
        return window;
    }

    private static StackPanel Field(string label, UIElement content, string? hint = null)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        panel.Children.Add(new TextBlock { Text = label, Style = Res<Style>("FieldLabel") });
        panel.Children.Add(content);
        // Importante: adiciona o bloco de dica sempre que hint não for null (mesmo vazio), pois
        // ShowNewVolume obtém a referência ao bloco via Children[^1].
        if (hint is not null)
        {
            panel.Children.Add(new TextBlock
            {
                Text = hint, FontSize = 11.5, Foreground = SecondaryBrush,
                Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap,
            });
        }
        return panel;
    }

    private static TextBox MakeTextBox(string text = "", int maxLength = 0)
    {
        var box = new TextBox { Text = text, Style = Res<Style>("InputBox") };
        if (maxLength > 0) box.MaxLength = maxLength;
        return box;
    }

    private static ComboBox MakeCombo()
    {
        return new ComboBox { Style = Res<Style>("InputCombo") };
    }

    private static InfoPanel MakeInfoPanel()
    {
        var border = new Border
        {
            Background = Res<Brush>("AccentSoft"),
            BorderBrush = CardBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 12),
        };
        var text = new TextBlock { Foreground = TextBrush, FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
        border.Child = text;
        return new InfoPanel(border, text);
    }

    private sealed record InfoPanel(Border Border, TextBlock Text);

    private static void AddButtons(StackPanel body, Window window, TextBlock error, string okText, Func<string?> onOk)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 8, 0, 0),
        };
        var cancel = new Button
        {
            Content = "Cancelar",
            Style = Res<Style>("SecondaryButton"),
            Width = 104,
            IsCancel = true,
            Margin = new Thickness(0, 0, 8, 0),
        };
        var ok = new Button
        {
            Content = okText,
            Style = Res<Style>("PrimaryButton"),
            Width = 104,
            IsDefault = true,
        };
        ok.Click += (_, _) =>
        {
            string? validationError = onOk();
            if (validationError is null)
            {
                window.DialogResult = true;
                return;
            }
            error.Text = validationError;
            error.Visibility = Visibility.Visible;
        };
        row.Children.Add(cancel);
        row.Children.Add(ok);
        body.Children.Add(row);
    }

    private static string SizeHint(long bytes) => SizeUtil.FormatBytes(bytes);

    private static long ParseSizeField(TextBox box, string what)
    {
        string text = box.Text.Trim();
        if (text.Length == 0) throw new PartitionException($"Informe {what}.");
        return SizeUtil.ParseSizeOrGigabytes(text);
    }

    private static IReadOnlyList<char> FreeLettersForUi()
    {
        var used = new HashSet<char>();
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                string name = drive.Name;
                if (name.Length >= 2 && char.IsLetter(name[0]) && name[1] == ':')
                    used.Add(char.ToUpperInvariant(name[0]));
            }
        }
        catch
        {
            // melhor esforço
        }
        var list = new List<char>();
        // D: normalmente é reservado em muitas instalações; letras livres de D: a Z:.
        for (char c = 'D'; c <= 'Z'; c++)
            if (!used.Contains(c)) list.Add(c);
        return list;
    }

    private static TextBlock MakeWarning(string text)
    {
        return new TextBlock
        {
            Text = text,
            FontSize = 12,
            Foreground = Res<Brush>("Danger"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6),
        };
    }

    // ------------------------------------------------------------------ novo volume

    public static NewVolumeRequest? ShowNewVolume(Window owner, DiskInfo disk, IReadOnlyList<AllocatableRegion> regions, long? preferredStartLba)
    {
        if (regions.Count == 0) return null;

        var window = MakeWindow(owner, "Novo volume", "Criar novo volume",
            $"Disco {disk.Number} — {SizeUtil.FormatBytes(disk.SizeBytes)} ({disk.StyleDisplay}). A partição será criada em espaço não alocado e formatada em seguida.",
            500, out var body, out var error);

        var info = MakeInfoPanel();
        body.Children.Add(info.Border);

        var regionChoices = regions.Select(r => new Choice<AllocatableRegion>(r,
            $"{SizeUtil.FormatBytes(r.MaxSectors * disk.SectorSize)} disponíveis — início em {SizeUtil.FormatBytes(r.StartLba * disk.SectorSize)} (setor {r.StartLba})")).ToList();
        var regionCombo = MakeCombo();
        regionCombo.ItemsSource = regionChoices;
        regionCombo.DisplayMemberPath = nameof(Choice<AllocatableRegion>.Text);
        var preferred = regionChoices.FirstOrDefault(c => c.Value.StartLba == preferredStartLba) ?? regionChoices[0];
        regionCombo.SelectedItem = preferred;

        StackPanel? regionField = null;
        if (regionChoices.Count > 1)
        {
            regionField = Field("Espaço não alocado", regionCombo, "Escolha em qual região livre a partição será criada.");
            body.Children.Add(regionField);
        }

        var sizeBox = MakeTextBox();
        var sizeField = Field("Tamanho", sizeBox, "");
        body.Children.Add(sizeField);
        var sizeHint = (TextBlock)sizeField.Children[^1];

        var fsBox = MakeCombo();
        var fsChoices = new List<Choice<FileSystemKind>>
        {
            new(FileSystemKind.Ntfs, "NTFS"),
            new(FileSystemKind.ExFat, "exFAT"),
            new(FileSystemKind.Fat32, "FAT32"),
            new(FileSystemKind.Raw, "Sem formatação (RAW)"),
        };
        fsBox.ItemsSource = fsChoices;
        fsBox.DisplayMemberPath = nameof(Choice<FileSystemKind>.Text);
        fsBox.SelectedIndex = 0;
        body.Children.Add(Field("Sistema de arquivos", fsBox));

        var labelBox = MakeTextBox("", 32);
        body.Children.Add(Field("Rótulo do volume", labelBox, "Opcional. Limite de 32 caracteres no NTFS e 11 no FAT32/exFAT."));

        var letterBox = MakeCombo();
        var letterChoices = new List<Choice<string>>
        {
            new("<auto>", "Automática (primeira letra livre)"),
            new("<none>", "Nenhuma (não montar)"),
        };
        foreach (char c in FreeLettersForUi())
            letterChoices.Add(new(c.ToString(), $"{c}:"));
        letterBox.ItemsSource = letterChoices;
        letterBox.DisplayMemberPath = nameof(Choice<string>.Text);
        letterBox.SelectedIndex = 0;
        body.Children.Add(Field("Letra de unidade", letterBox));

        var quickBox = new CheckBox
        {
            Content = "Formatação rápida",
            IsChecked = true,
            Foreground = TextBrush,
            Margin = new Thickness(0, 0, 0, 6),
        };
        body.Children.Add(quickBox);

        void UpdateSize(bool resetText)
        {
            var region = (AllocatableRegion)((Choice<AllocatableRegion>)regionCombo.SelectedItem).Value;
            long maxBytes = region.MaxSectors * disk.SectorSize;
            long minBytes = Math.Max(disk.SectorSize, LayoutPlanner.DefaultAlignmentBytes);
            if (minBytes > maxBytes) minBytes = maxBytes;
            sizeHint.Text = $"Máximo: {SizeHint(maxBytes)}. Mínimo: {SizeHint(minBytes)}. Ex.: 2 GB, 512 MB (sem unidade = GB).";
            if (resetText) sizeBox.Text = SizeUtil.FormatBytes(maxBytes);
            long current = region.MaxSectors * disk.SectorSize;
            info.Text.Text = $"Espaço selecionado: {SizeUtil.FormatBytes(current)}. Tamanho da partição e do volume será arredondado para baixo em múltiplos de 1 MB." +
                             (disk.Style == PartitionStyle.Mbr ? " Limite MBR: 2 TB." : "");
            quickBox.IsEnabled = ((Choice<FileSystemKind>)fsBox.SelectedItem).Value != FileSystemKind.Raw;
        }

        bool initialized = false;
        UpdateSize(resetText: true);
        regionCombo.SelectionChanged += (_, _) => UpdateSize(resetText: true);
        fsBox.SelectionChanged += (_, _) => UpdateSize(resetText: false);
        initialized = true;

        NewVolumeRequest? result = null;
        AddButtons(body, window, error, "Criar", () =>
        {
            try
            {
                if (!initialized) return "Selecione os parâmetros do volume.";
                var region = ((Choice<AllocatableRegion>)regionCombo.SelectedItem).Value;
                long maxBytes = region.MaxSectors * disk.SectorSize;
                long alignSectors = Math.Max(1, LayoutPlanner.DefaultAlignmentBytes / disk.SectorSize);
                long minBytes = alignSectors * disk.SectorSize;
                long sizeBytes;
                try
                {
                    sizeBytes = ParseSizeOrGigabytes(sizeBox, "o tamanho do volume");
                }
                catch (PartitionException ex)
                {
                    return ex.Message;
                }
                if (sizeBytes <= 0) return "Informe um tamanho maior que zero.";
                if (sizeBytes > maxBytes)
                    return $"O tamanho solicitado ({SizeUtil.FormatBytes(sizeBytes)}) excede o espaço disponível ({SizeUtil.FormatBytes(maxBytes)}).";
                long requestedSectors = (sizeBytes + disk.SectorSize - 1) / disk.SectorSize;
                long effectiveSectors = LayoutPlanner.AlignDown(requestedSectors, alignSectors);
                if (effectiveSectors <= 0 && requestedSectors >= alignSectors) effectiveSectors = alignSectors;
                if (effectiveSectors < alignSectors)
                    return $"O tamanho mínimo de uma partição é {SizeUtil.FormatBytes(minBytes)}.";
                if (effectiveSectors > region.MaxSectors)
                    return $"O tamanho solicitado excede o espaço disponível ({SizeUtil.FormatBytes(maxBytes)}).";

                var fs = ((Choice<FileSystemKind>)fsBox.SelectedItem).Value;
                string label = labelBox.Text.Trim();
                if (fs == FileSystemKind.Raw) label = "";
                var letterChoice = ((Choice<string>)letterBox.SelectedItem).Value;
                LetterMode mode;
                char? letter = null;
                if (letterChoice == "<auto>") mode = LetterMode.Auto;
                else if (letterChoice == "<none>") mode = LetterMode.None;
                else { mode = LetterMode.Specific; letter = letterChoice[0]; }
                bool quick = quickBox.IsChecked == true;

                result = new NewVolumeRequest(region.StartLba, region.MaxSectors, sizeBytes, fs, label, mode, letter, quick);
                return null;
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        });

        return window.ShowDialog() == true ? result : null;
    }

    private static long ParseSizeOrGigabytes(TextBox box, string what)
    {
        string text = box.Text.Trim();
        if (text.Length == 0) throw new PartitionException($"Informe {what}.");
        return SizeUtil.ParseSizeOrGigabytes(text);
    }

    // ------------------------------------------------------------------ redimensionar

    public static ShrinkOptions? ShowShrink(Window owner, DiskInfo disk, PartitionInfo part)
    {
        var vol = part.Volume!;
        var window = MakeWindow(owner, "Encolher partição", "Encolher partição e volume",
            $"Partição {part.Number} do disco {disk.Number} — tamanho atual {SizeUtil.FormatBytes(part.Length)}. O volume NTFS será reduzido antes da partição, preservando os dados.",
            480, out var body, out var error);

        var info = MakeInfoPanel();
        long ntfsBytes = vol.NtfsNumberSectors > 0 ? vol.NtfsNumberSectors * disk.SectorSize : vol.TotalBytes;
        long usedBytes = Math.Max(0, ntfsBytes - Math.Max(0, vol.FreeBytes));
        info.Text.Text = $"Volume NTFS: {SizeUtil.FormatBytes(ntfsBytes)} · {SizeUtil.FormatBytes(Math.Max(0, vol.FreeBytes))} livres · {SizeUtil.FormatBytes(usedBytes)} em uso.";
        body.Children.Add(info.Border);

        var newSizeBox = MakeTextBox();
        body.Children.Add(Field("Novo tamanho", newSizeBox,
            $"Ex.: 2 GB ou 1,5 GB (sem unidade = GB). Use uma das duas opções. O fim da partição será alinhado em 1 MB."));

        var byBox = MakeTextBox();
        body.Children.Add(Field("Ou reduzir em", byBox,
            $"Ex.: 500 MB. Tamanho atual: {SizeUtil.FormatBytes(part.Length)}."));

        ShrinkOptions? result = null;
        AddButtons(body, window, error, "Encolher", () =>
        {
            try
            {
                bool hasNew = !string.IsNullOrWhiteSpace(newSizeBox.Text);
                bool hasBy = !string.IsNullOrWhiteSpace(byBox.Text);
                if (hasNew == hasBy)
                    return "Informe apenas uma das opções: o novo tamanho ou quanto reduzir.";
                long? toBytes = null, byBytes = null;
                if (hasNew)
                {
                    toBytes = SizeUtil.ParseSizeOrGigabytes(newSizeBox.Text);
                    if (toBytes >= part.Length)
                        return $"O novo tamanho deve ser menor que o tamanho atual ({SizeUtil.FormatBytes(part.Length)}).";
                }
                else
                {
                    byBytes = SizeUtil.ParseSizeOrGigabytes(byBox.Text);
                    if (byBytes >= part.Length)
                        return $"Não é possível reduzir {SizeUtil.FormatBytes(byBytes.Value)}: a partição tem apenas {SizeUtil.FormatBytes(part.Length)}.";
                }
                result = new ShrinkOptions { ToBytes = toBytes, ByBytes = byBytes };
                return null;
            }
            catch (PartitionException ex)
            {
                return ex.Message;
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        });
        return window.ShowDialog() == true ? result : null;
    }

    public static ExtendOptions? ShowExtend(Window owner, DiskInfo disk, PartitionInfo part, FreeRegion gap)
    {
        long maxEnd = LayoutPlanner.ComputeMaxExtendEnd(part.EndLba, gap.EndLba, disk.SectorSize);
        long maxDeltaSectors = Math.Max(0, maxEnd - part.EndLba);
        long maxBytes = maxDeltaSectors * disk.SectorSize;
        long newSizeMax = (part.LengthSectors + maxDeltaSectors) * disk.SectorSize;

        var window = MakeWindow(owner, "Estender partição", "Estender partição",
            $"Partição {part.Number} do disco {disk.Number} — tamanho atual {SizeUtil.FormatBytes(part.Length)}. Há {SizeUtil.FormatBytes(maxBytes)} livres imediatamente após ela.",
            480, out var body, out var error);

        var info = MakeInfoPanel();
        info.Text.Text = $"Tamanho máximo após estender: {SizeUtil.FormatBytes(newSizeMax)} (+{SizeUtil.FormatBytes(maxBytes)})." +
                         (part.Volume is { HasFileSystem: true } v ? $" O sistema de arquivos {v.DisplayName} será estendido junto." : " A partição não possui sistema de arquivos reconhecido.");
        body.Children.Add(info.Border);

        var byBox = MakeTextBox();
        body.Children.Add(Field("Estender em", byBox,
            $"Opcional. Deixe vazio para usar todo o espaço disponível ({SizeUtil.FormatBytes(maxBytes)}). Ex.: 1 GB (sem unidade = GB)."));

        ExtendOptions? result = null;
        AddButtons(body, window, error, "Estender", () =>
        {
            try
            {
                long? byBytes = null;
                if (!string.IsNullOrWhiteSpace(byBox.Text))
                {
                    byBytes = SizeUtil.ParseSizeOrGigabytes(byBox.Text);
                    if (byBytes <= 0) return "Informe um tamanho maior que zero.";
                    if (byBytes > maxBytes)
                        return $"O máximo disponível adjacente é {SizeUtil.FormatBytes(maxBytes)}.";
                }
                result = new ExtendOptions { ByBytes = byBytes };
                return null;
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        });
        return window.ShowDialog() == true ? result : null;
    }

    // ------------------------------------------------------------------ formatar

    public static FormatRequest? ShowFormat(Window owner, DiskInfo disk, PartitionInfo part)
    {
        var vol = part.Volume!;
        var window = MakeWindow(owner, "Formatar volume", "Formatar volume",
            $"Partição {part.Number} do disco {disk.Number} — {SizeUtil.FormatBytes(part.Length)}" +
            (vol.DriveLetter is string dl ? $" · {dl}:" : "") +
            ". A formatação apaga todos os dados do volume.",
            460, out var body, out var error);

        body.Children.Add(MakeWarning("Atenção: todos os arquivos deste volume serão apagados. Esta ação não pode ser desfeita."));

        var fsBox = MakeCombo();
        var fsChoices = new List<Choice<FileSystemKind>>
        {
            new(FileSystemKind.Ntfs, "NTFS"),
            new(FileSystemKind.ExFat, "exFAT"),
            new(FileSystemKind.Fat32, "FAT32"),
        };
        fsBox.ItemsSource = fsChoices;
        fsBox.DisplayMemberPath = nameof(Choice<FileSystemKind>.Text);
        fsBox.SelectedIndex = 0;
        body.Children.Add(Field("Sistema de arquivos", fsBox));

        var labelBox = MakeTextBox(vol.Label ?? "", 32);
        body.Children.Add(Field("Rótulo do volume", labelBox));

        var quickBox = new CheckBox
        {
            Content = "Formatação rápida",
            IsChecked = true,
            Foreground = TextBrush,
            Margin = new Thickness(0, 0, 0, 6),
        };
        body.Children.Add(quickBox);

        FormatRequest? result = null;
        AddButtons(body, window, error, "Formatar", () =>
        {
            var fs = ((Choice<FileSystemKind>)fsBox.SelectedItem).Value;
            string label = labelBox.Text.Trim();
            if (fs == FileSystemKind.Fat32 && part.Length > 32L * 1024 * 1024 * 1024)
                return "O FAT32 não é suportado pelo Windows em volumes maiores que 32 GB. Escolha NTFS ou exFAT.";
            result = new FormatRequest(fs, label, quickBox.IsChecked == true);
            return null;
        });
        return window.ShowDialog() == true ? result : null;
    }

    // ------------------------------------------------------------------ rótulo

    public static string? ShowLabel(Window owner, DiskInfo disk, PartitionInfo part)
    {
        var vol = part.Volume!;
        var window = MakeWindow(owner, "Rótulo do volume", "Rótulo do volume",
            $"Partição {part.Number} do disco {disk.Number}" + (vol.DriveLetter is string dl ? $" ({dl}:)" : "") + ". Deixe vazio para remover o rótulo.",
            420, out var body, out var error);

        var labelBox = MakeTextBox(vol.Label ?? "", vol.IsNtfs || vol.IsRefs ? 32 : 11);
        body.Children.Add(Field("Novo rótulo", labelBox, "Não use os caracteres \" * / \\ < > ? | :."));

        string? result = null;
        AddButtons(body, window, error, "Salvar", () =>
        {
            result = labelBox.Text.Trim();
            return null;
        });
        return window.ShowDialog() == true ? result : null;
    }

    // ------------------------------------------------------------------ letra

    public static LetterRequest? ShowLetter(Window owner, DiskInfo disk, PartitionInfo part)
    {
        var vol = part.Volume!;
        var window = MakeWindow(owner, "Letra de unidade", "Letra de unidade",
            $"Partição {part.Number} do disco {disk.Number}" + (vol.DriveLetters.Count > 0 ? $" — letra atual: {string.Join(", ", vol.DriveLetters.Select(l => l + ":"))}" : " — sem letra de unidade") + ".",
            420, out var body, out var error);

        var freeLetters = FreeLettersForUi();
        var removeRadio = new RadioButton
        {
            Content = "Nenhuma letra (não montar o volume)",
            GroupName = "letterMode",
            Foreground = TextBrush,
            Margin = new Thickness(0, 0, 0, 8),
        };
        body.Children.Add(removeRadio);

        var assignRadio = new RadioButton
        {
            Content = "Atribuir letra:",
            GroupName = "letterMode",
            Foreground = TextBrush,
            Margin = new Thickness(0, 0, 0, 6),
            IsChecked = true,
        };
        body.Children.Add(assignRadio);

        var letterBox = MakeCombo();
        letterBox.ItemsSource = freeLetters.Select(c => c.ToString()).ToList();
        letterBox.Margin = new Thickness(22, 0, 0, 0);
        if (letterBox.Items.Count > 0) letterBox.SelectedIndex = 0;
        body.Children.Add(letterBox);

        if (freeLetters.Count == 0)
        {
            assignRadio.IsEnabled = false;
            letterBox.IsEnabled = false;
            removeRadio.IsChecked = true;
        }

        LetterRequest? result = null;
        AddButtons(body, window, error, "Aplicar", () =>
        {
            if (removeRadio.IsChecked == true)
            {
                result = new LetterRequest(null);
                return null;
            }
            if (letterBox.SelectedItem is not string selected || selected.Length != 1)
                return "Não há letras de unidade livres (D: a Z:). Escolha 'Nenhuma letra'.";
            result = new LetterRequest(selected[0]);
            return null;
        });
        return window.ShowDialog() == true ? result : null;
    }

    // ------------------------------------------------------------------ inicializar disco

    public static PartitionStyle? ShowInitialize(Window owner, DiskInfo disk)
    {
        var window = MakeWindow(owner, "Inicializar disco", "Inicializar disco",
            $"Disco {disk.Number} — {SizeUtil.FormatBytes(disk.SizeBytes)} não possui uma tabela de partições reconhecida.",
            460, out var body, out var error);

        body.Children.Add(MakeWarning("Atenção: inicializar grava uma nova tabela de partições no início e no fim do disco e apaga qualquer estrutura de disco anterior. Todos os dados do disco ficarão inacessíveis."));

        bool gptDefault = disk.SizeBytes > 2L * 1024 * 1024 * 1024 * 1024;
        var mbrRadio = new RadioButton
        {
            Content = "MBR (Master Boot Record) — até 2 TB, 4 partições primárias",
            GroupName = "style",
            Foreground = TextBrush,
            Margin = new Thickness(0, 0, 0, 8),
            IsChecked = !gptDefault,
        };
        var gptRadio = new RadioButton
        {
            Content = "GPT (GUID Partition Table) — recomendado para discos modernos e > 2 TB",
            GroupName = "style",
            Foreground = TextBrush,
            Margin = new Thickness(0, 0, 0, 8),
            IsChecked = gptDefault,
        };
        body.Children.Add(mbrRadio);
        body.Children.Add(gptRadio);

        PartitionStyle? result = null;
        AddButtons(body, window, error, "Inicializar", () =>
        {
            result = gptRadio.IsChecked == true ? PartitionStyle.Gpt : PartitionStyle.Mbr;
            return null;
        });
        return window.ShowDialog() == true ? result : null;
    }
}
