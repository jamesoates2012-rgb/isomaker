using System.Diagnostics;

namespace ISOCreator;

public sealed class MainForm : Form
{
    private readonly TextBox nameBox = new() { Dock = DockStyle.Fill, PlaceholderText = "Name of the ISO" };
    private readonly ListView list = new()
    {
        Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, AllowDrop = true,
        HideSelection = false, BorderStyle = BorderStyle.None,
    };
    private readonly Label hint = new()
    {
        Dock = DockStyle.Fill, AllowDrop = true, TextAlign = ContentAlignment.MiddleCenter,
        Text = "Drag and drop files and folders here",
        ForeColor = SystemColors.GrayText, BackColor = SystemColors.Window,
        Font = new Font("Segoe UI", 12f),
    };
    private readonly Label totalLabel = new() { AutoSize = true, Anchor = AnchorStyles.Left, Text = "No items" };
    private readonly Button removeButton = new() { Text = "Remove", AutoSize = true };
    private readonly Button clearButton = new() { Text = "Clear", AutoSize = true };
    private readonly ProgressBar progressBar = new() { Dock = DockStyle.Fill, Height = 22, Margin = new Padding(0, 3, 8, 3) };
    private readonly Label percentLabel = new()
    {
        AutoSize = false, Width = 56, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight,
        Font = new Font("Segoe UI", 11f, FontStyle.Bold), Text = "",
    };
    private readonly Label statusLabel = new() { Dock = DockStyle.Fill, AutoSize = false, Height = 24, AutoEllipsis = true, Text = "Ready" };
    private readonly Button createButton = new()
    {
        Text = "Create ISO", AutoSize = true, Anchor = AnchorStyles.None,
        Padding = new Padding(20, 4, 20, 4), Font = new Font("Segoe UI", 10.5f, FontStyle.Bold),
    };

    private readonly List<Item> items = [];
    private bool nameEdited, settingName, busy, closeAfterBuild;
    private CancellationTokenSource? cts;

    private sealed class Item(string path, ListViewItem row)
    {
        public string Path { get; } = path;
        public ListViewItem Row { get; } = row;
        public long? Size { get; set; }
    }

    public MainForm()
    {
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96f, 96f);
        AutoScaleMode = AutoScaleMode.Dpi;
        Version version = typeof(MainForm).Assembly.GetName().Version ?? new Version(1, 0, 0);
        Text = $"ISO Creator v{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}";
        Font = new Font("Segoe UI", 10f);
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(580, 620);
        MinimumSize = new Size(460, 520);

        var assembly = typeof(MainForm).Assembly;
        using (Stream? iconStream = assembly.GetManifestResourceStream("ISOCreator.disc.ico"))
            if (iconStream != null) Icon = new Icon(iconStream);

        // Title graphic across the top (white background, matches the artwork).
        var header = new PictureBox
        {
            Dock = DockStyle.Top, Height = 140, SizeMode = PictureBoxSizeMode.Zoom,
            BackColor = Color.White, Margin = Padding.Empty,
        };
        using (Stream? headerStream = assembly.GetManifestResourceStream("ISOCreator.header.png"))
        {
            if (headerStream != null)
            {
                var buffer = new MemoryStream(); // Image.FromStream needs its stream kept open.
                headerStream.CopyTo(buffer);
                header.Image = Image.FromStream(buffer);
            }
        }
        AllowDrop = true;

        list.Columns.Add("Name", 300);
        list.Columns.Add("Type", 80);
        list.Columns.Add("Size", 120, HorizontalAlignment.Right);

        // "ISO name: [_______] .iso → Desktop"
        var nameRow = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3, Margin = new Padding(0, 0, 0, 8) };
        nameRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        nameRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        nameRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        nameRow.Controls.Add(new Label { Text = "ISO name:", AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
        nameRow.Controls.Add(nameBox, 1, 0);
        nameRow.Controls.Add(new Label { Text = ".iso  → Desktop", AutoSize = true, Anchor = AnchorStyles.Left, ForeColor = SystemColors.GrayText }, 2, 0);

        // Drop area: the list, with a hint on top while it is empty.
        var dropArea = new Panel { Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle, AllowDrop = true };
        dropArea.Controls.Add(list);
        dropArea.Controls.Add(hint);
        hint.BringToFront();

        var buttonsRow = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 3, Margin = new Padding(0, 6, 0, 6) };
        buttonsRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        buttonsRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        buttonsRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        buttonsRow.Controls.Add(totalLabel, 0, 0);
        buttonsRow.Controls.Add(removeButton, 1, 0);
        buttonsRow.Controls.Add(clearButton, 2, 0);

        var main = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, Padding = new Padding(12) };
        main.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        main.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        main.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        main.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        main.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        main.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        main.Controls.Add(nameRow, 0, 0);
        main.Controls.Add(dropArea, 0, 1);
        main.Controls.Add(buttonsRow, 0, 2);
        var progressRow = new TableLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, ColumnCount = 2, Margin = Padding.Empty };
        progressRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        progressRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 60));
        progressRow.Controls.Add(progressBar, 0, 0);
        progressRow.Controls.Add(percentLabel, 1, 0);
        main.Controls.Add(progressRow, 0, 3);
        main.Controls.Add(statusLabel, 0, 4);
        main.Controls.Add(createButton, 0, 5);
        Controls.Add(main);   // Fill: added first so the header docks above it.
        Controls.Add(header);

        foreach (Control c in new Control[] { this, dropArea, list, hint })
        {
            c.DragEnter += OnDragEnter;
            c.DragDrop += OnDragDrop;
        }
        nameBox.TextChanged += (_, _) => { if (!settingName) nameEdited = nameBox.Text.Length > 0; };
        removeButton.Click += (_, _) => RemoveSelected();
        clearButton.Click += (_, _) => ClearAll();
        list.KeyDown += (_, e) => { if (e.KeyCode == Keys.Delete) RemoveSelected(); };
        list.SelectedIndexChanged += (_, _) => UpdateUi();
        createButton.Click += async (_, _) =>
        {
            if (busy) cts?.Cancel();
            else await CreateIsoAsync();
        };
        AcceptButton = createButton;

        ResumeLayout(false);
        UpdateUi();
    }

    // --- Drag and drop -----------------------------------------------------

    private void OnDragEnter(object? sender, DragEventArgs e)
    {
        e.Effect = !busy && e.Data?.GetDataPresent(DataFormats.FileDrop) == true
            ? DragDropEffects.Copy
            : DragDropEffects.None;
    }

    private void OnDragDrop(object? sender, DragEventArgs e)
    {
        if (busy || e.Data?.GetData(DataFormats.FileDrop) is not string[] dropped) return;

        var skipped = new List<string>();
        foreach (string raw in dropped)
        {
            string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
            string name = Path.GetFileName(path);
            bool isDir = Directory.Exists(path);

            if (name.Length == 0)
            {
                skipped.Add($"{path}  (a whole drive can't be added; drag in the folders inside it instead)");
                continue;
            }
            if (!isDir && !File.Exists(path)) continue;
            if (items.Any(i => string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase))) continue;
            if (items.Any(i => string.Equals(Path.GetFileName(i.Path), name, StringComparison.OrdinalIgnoreCase)))
            {
                skipped.Add($"{name}  (something with the same name is already in the list)");
                continue;
            }
            AddItem(path, isDir);
        }

        if (!nameEdited && items.Count > 0)
        {
            string first = items[0].Path;
            settingName = true;
            nameBox.Text = Directory.Exists(first) ? Path.GetFileName(first) : Path.GetFileNameWithoutExtension(first);
            settingName = false;
        }

        UpdateUi();

        if (skipped.Count > 0)
        {
            MessageBox.Show(this, "These items were skipped:\n\n" + string.Join("\n", skipped),
                "ISO Creator", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    private void AddItem(string path, bool isDir)
    {
        var row = new ListViewItem([Path.GetFileName(path), isDir ? "Folder" : "File", isDir ? "Calculating…" : ""]);
        var item = new Item(path, row);
        items.Add(item);
        list.Items.Add(row);

        if (!isDir)
        {
            item.Size = new FileInfo(path).Length;
            row.SubItems[2].Text = IsoBuilder.FormatSize(item.Size.Value);
            return;
        }

        Task.Run(() => GetFolderSize(path)).ContinueWith(t =>
        {
            if (!items.Contains(item)) return;
            item.Size = t.Result;
            row.SubItems[2].Text = IsoBuilder.FormatSize(t.Result);
            UpdateUi();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private static long GetFolderSize(string path)
    {
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 };
            return new DirectoryInfo(path).EnumerateFiles("*", options).Sum(f => f.Length);
        }
        catch
        {
            return 0;
        }
    }

    private void RemoveSelected()
    {
        if (busy) return;
        foreach (ListViewItem row in list.SelectedItems.Cast<ListViewItem>().ToList())
        {
            items.RemoveAll(i => i.Row == row);
            list.Items.Remove(row);
        }
        UpdateUi();
    }

    private void ClearAll()
    {
        if (busy) return;
        items.Clear();
        list.Items.Clear();
        if (!nameEdited) { settingName = true; nameBox.Text = ""; settingName = false; }
        UpdateUi();
    }

    private void UpdateUi()
    {
        hint.Visible = items.Count == 0;

        if (items.Count == 0)
        {
            totalLabel.Text = "No items";
        }
        else
        {
            long total = items.Sum(i => i.Size ?? 0);
            bool pending = items.Any(i => i.Size == null);
            totalLabel.Text = $"{items.Count} item{(items.Count == 1 ? "" : "s")}  ·  {IsoBuilder.FormatSize(total)}{(pending ? " (calculating…)" : "")}";
        }

        nameBox.Enabled = !busy;
        list.Enabled = !busy;
        removeButton.Enabled = !busy && list.SelectedItems.Count > 0;
        clearButton.Enabled = !busy && items.Count > 0;
        createButton.Enabled = busy || items.Count > 0;
        createButton.Text = busy ? "Cancel" : "Create ISO";
    }

    // --- Building ----------------------------------------------------------

    private async Task CreateIsoAsync()
    {
        if (busy || items.Count == 0) return;

        string baseName = IsoBuilder.SanitizeFileName(nameBox.Text);
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        string output = IsoBuilder.GetUniquePath(desktop, baseName);
        string label = IsoBuilder.SanitizeVolumeLabel(baseName);
        var paths = items.Select(i => i.Path).ToList();

        busy = true;
        cts = new CancellationTokenSource();
        UpdateUi();

        var progress = new Progress<IsoProgress>(p =>
        {
            if (!busy) return;
            statusLabel.Text = p.Status;
            if (p.Percent < 0)
            {
                progressBar.Style = ProgressBarStyle.Marquee;
                percentLabel.Text = "";
            }
            else
            {
                progressBar.Style = ProgressBarStyle.Continuous;
                progressBar.Value = p.Percent;
                percentLabel.Text = $"{p.Percent}%";
            }
        });

        bool success = false;
        try
        {
            await Task.Run(() => IsoBuilder.Build(paths, label, output, progress, cts.Token));
            success = true;
        }
        catch (OperationCanceledException)
        {
            statusLabel.Text = "Cancelled.";
        }
        catch (Exception ex)
        {
            statusLabel.Text = "Failed to create the ISO.";
            MessageBox.Show(this, "The ISO could not be created:\n\n" + ex.Message,
                "ISO Creator", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            busy = false;
            cts.Dispose();
            cts = null;
            progressBar.Style = ProgressBarStyle.Continuous;
            progressBar.Value = success ? 100 : 0;
            percentLabel.Text = success ? "100%" : "";
            UpdateUi();
        }

        if (closeAfterBuild)
        {
            Close();
            return;
        }

        if (success)
        {
            statusLabel.Text = $"Saved {Path.GetFileName(output)} to your Desktop.";
            var answer = MessageBox.Show(this, $"ISO created:\n{output}\n\nShow it in File Explorer?",
                "ISO Creator", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
            if (answer == DialogResult.Yes)
                Process.Start("explorer.exe", $"/select,\"{output}\"");
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (busy)
        {
            e.Cancel = true;
            var answer = MessageBox.Show(this, "An ISO is still being created. Cancel it and close?",
                "ISO Creator", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (answer == DialogResult.Yes)
            {
                closeAfterBuild = true;
                cts?.Cancel();
            }
        }
        base.OnFormClosing(e);
    }
}
