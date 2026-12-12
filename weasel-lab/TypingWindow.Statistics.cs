using System;
using System.Drawing;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private Label draftCharacterCount;
    private string draftCountedText = "";
    private int draftDocumentCharacters;
    private (int Start, int Length) draftCountedSelection;
    private System.Windows.Forms.Timer draftSelectionCountTimer;
    private string draftLastCloudModel;
    private TrialCloudDecoder.CloudUsage draftLastCloudUsage;
    private long? draftTotalInputTokens;
    private long? draftTotalOutputTokens;
    private long? draftTotalReasoningTokens;
    private long? draftTotalCachedInputTokens;
    private long? draftTotalCacheWriteTokens;
    private int draftCloudResponseCount;
    private int draftCloudReportedCount;
    private ToolStripDropDown draftCloudUsagePopup;

    private Control CreateDraftCharacterCount()
    {
        draftCharacterCount = new Label
        {
            AutoSize = true, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleRight,
            Margin = new Padding(6, 0, 6, 0), ForeColor = TrialDocumentEditor.SecondaryInk,
            AccessibleName = "文档及选区字符数"
        };
        draftTools.SetToolTip(draftCharacterCount, "字符数含标点和 Markdown 符号，空白不计");
        draftSelectionCountTimer = new System.Windows.Forms.Timer { Interval = 50 };
        draftSelectionCountTimer.Tick += (_, _) => UpdateDraftCharacterCount();
        draftCharacterCount.Disposed += (_, _) => draftSelectionCountTimer.Dispose();
        BindDraftCharacterCount(DraftEditor);
        RefreshDraftCharacterCount();
        return draftCharacterCount;
    }

    private void BindDraftCharacterCount(TrialDocumentEditor document)
    {
        document.TextChanged += (_, _) => { if (document == editor) RefreshDraftCharacterCount(); };
        document.SelectionChanged += (_, _) =>
        {
            if (document != editor) return;
            // Coalesce drag events without postponing the final count or keyboard selections.
            if ((Control.MouseButtons & MouseButtons.Left) != 0) draftSelectionCountTimer.Start();
            else UpdateDraftCharacterCount();
        };
        document.MouseUp += (_, e) =>
        {
            if (document == editor && e.Button == MouseButtons.Left && draftSelectionCountTimer.Enabled)
                UpdateDraftCharacterCount();
        };
    }

    private void RefreshDraftCharacterCount()
    {
        draftCountedText = DraftEditor.DocumentText;
        draftDocumentCharacters = CountDraftCharacters(draftCountedText);
        draftCountedSelection = (-1, -1);
        UpdateDraftCharacterCount();
    }

    private void UpdateDraftCharacterCount()
    {
        draftSelectionCountTimer.Stop();
        int start = Math.Clamp(DraftEditor.SourceSelectionStart, 0, draftCountedText.Length);
        int length = Math.Clamp(DraftEditor.SourceSelectionLength, 0, draftCountedText.Length - start);
        if (length == 0) start = 0;
        if (draftCountedSelection == (start, length)) return;
        draftCountedSelection = (start, length);
        if (length == 0)
        {
            draftCharacterCount.Text = $"{draftDocumentCharacters:N0} 字符";
            return;
        }
        int count = length == draftCountedText.Length ? draftDocumentCharacters :
            CountDraftCharacters(draftCountedText.AsSpan(start, length));
        draftCharacterCount.Text = $"选中 {count:N0} / {draftDocumentCharacters:N0} 字符";
    }

    private static int CountDraftCharacters(ReadOnlySpan<char> value)
    {
        int count = 0;
        while (!value.IsEmpty)
        {
            int length = StringInfo.GetNextTextElementLength(value);
            if (!value[..length].IsWhiteSpace()) count++;
            value = value[length..];
        }
        return count;
    }

    private async Task<TrialCloudDecoder.DecodeResult> DecodeAndRecordDraftCloudAsync(TrialCloudDecoder decoder,
        string model, TrialCloudRequest request, CancellationToken cancellationToken)
    {
        bool recorded = false;
        model = (request.Automatic ? "自动校对 · " : "手动改句 · ") + model;
        var response = await decoder.DecodeWithUsageAsync(request, cancellationToken, usage =>
        {
            recorded = true;
            Post(() => RecordDraftCloudUsage(model, usage));
        }).ConfigureAwait(false);
        if (!recorded)
        {
            var usage = new TrialCloudDecoder.CloudUsage(response.InputTokens, response.OutputTokens,
                response.ReasoningTokens, response.CachedInputTokens, response.CacheWriteTokens);
            Post(() => RecordDraftCloudUsage(model, usage));
        }
        return response;
    }

    private void RecordDraftCloudUsage(string model, TrialCloudDecoder.CloudUsage usage)
    {
        draftLastCloudModel = model;
        draftLastCloudUsage = usage;
        draftCloudResponseCount++;
        if (usage.InputTokens.HasValue || usage.OutputTokens.HasValue || usage.ReasoningTokens.HasValue ||
            usage.CachedInputTokens.HasValue || usage.CacheWriteTokens.HasValue)
            draftCloudReportedCount++;
        draftTotalInputTokens = AddTotal(draftTotalInputTokens, usage.InputTokens);
        draftTotalOutputTokens = AddTotal(draftTotalOutputTokens, usage.OutputTokens);
        draftTotalReasoningTokens = AddTotal(draftTotalReasoningTokens, usage.ReasoningTokens);
        draftTotalCachedInputTokens = AddTotal(draftTotalCachedInputTokens, usage.CachedInputTokens);
        draftTotalCacheWriteTokens = AddTotal(draftTotalCacheWriteTokens, usage.CacheWriteTokens);
        UpdateDraftCloudFooter();

        static long? AddTotal(long? total, int? value) => value.HasValue ? total.GetValueOrDefault() + value.Value : total;
    }

    private void ShowDraftCloudUsage() => ShowDraftCloudUsageCard(draftStatus,
        new Point(draftStatus.Width, 0), ToolStripDropDownDirection.AboveLeft);

    private void ShowDraftCloudUsageFromFileMenu() => ShowDraftCloudUsageCard(draftFileButton,
        new Point(0, draftFileButton.Height), ToolStripDropDownDirection.BelowRight);

    private void ShowDraftCloudUsageCard(Control anchor, Point position, ToolStripDropDownDirection direction)
    {
        draftCloudUsagePopup?.Dispose();
        var card = CreateDraftCloudUsageCard();
        var dropDown = new ToolStripDropDown
        {
            AccessibleName = "云端用量", BackColor = DraftPalette.Current.CloudPaper, ForeColor = TrialDocumentEditor.Ink,
            Padding = new Padding(DraftPopupPixels(1)), Renderer = new DraftPopupRenderer(this, cloud: true)
        };
        dropDown.Items.Add(new ToolStripControlHost(card)
        {
            AutoSize = false, Size = card.Size, Margin = Padding.Empty, Padding = Padding.Empty
        });
        StyleDraftDropDown(dropDown);
        dropDown.Closed += (_, e) =>
        {
            if (e.CloseReason == ToolStripDropDownCloseReason.Keyboard && !IsDisposed && !Disposing) DraftEditor.Focus();
        };
        draftCloudUsagePopup = dropDown;
        dropDown.Show(anchor, position, direction);
    }

    private Control CreateDraftCloudUsageCard()
    {
        int Px(int value) => DraftPopupPixels(value);
        var palette = DraftPalette.Current;
        bool hasUsage = draftCloudReportedCount > 0;
        var card = new TableLayoutPanel
        {
            BackColor = palette.CloudPaper, ColumnCount = 3, RowCount = 0, Margin = Padding.Empty,
            Padding = new Padding(Px(15), Px(10), Px(15), Px(11))
        };
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 40));
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 30));
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 30));

        var headingFont = new Font(Font, FontStyle.Bold);
        card.Disposed += (_, _) => headingFont.Dispose();
        int height = card.Padding.Vertical;
        AddFullRow("云端用量", palette.Ink, 26, headingFont);

        if (!hasUsage)
        {
            AddFullRow(draftCloudResponseCount == 0 ? "本次运行暂无用量" : "接口未返回 token 用量", palette.SecondaryInk, 28);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(draftLastCloudModel))
                AddFullRow(draftLastCloudModel, palette.SecondaryInk, 23);
            AddRow("token", "最近一次", "本次累计", palette.SecondaryInk, palette.SecondaryInk, 27);
            int divider = AddRowHeight(1);
            var rule = new Panel { BackColor = palette.CloudBorder, Dock = DockStyle.Fill, Margin = Padding.Empty };
            card.Controls.Add(rule, 0, divider);
            card.SetColumnSpan(rule, 3);

            var latest = draftLastCloudUsage;
            AddMetric("输入", latest?.InputTokens, draftTotalInputTokens);
            if (draftTotalCachedInputTokens.HasValue)
                AddMetric("缓存命中", latest?.CachedInputTokens, draftTotalCachedInputTokens, detail: true);
            if (draftTotalCacheWriteTokens.HasValue)
                AddMetric("缓存写入", latest?.CacheWriteTokens, draftTotalCacheWriteTokens, detail: true);
            AddMetric("输出", latest?.OutputTokens, draftTotalOutputTokens);
            if (draftTotalReasoningTokens.HasValue)
                AddMetric("模型推理", latest?.ReasoningTokens, draftTotalReasoningTokens, detail: true);
            string responses = draftCloudReportedCount == draftCloudResponseCount
                ? $"{draftCloudReportedCount:N0} 次响应"
                : $"{draftCloudReportedCount:N0} / {draftCloudResponseCount:N0} 次响应提供用量";
            AddFullRow(responses, palette.SecondaryInk, 25);
        }

        card.Size = new Size(Px(hasUsage ? 322 : 226), height);
        return card;

        void AddMetric(string label, int? latest, long? total, bool detail = false) => AddRow(label, latest?.ToString("N0") ?? "—",
            total?.ToString("N0") ?? "—", detail ? palette.SecondaryInk : palette.Ink,
            detail ? palette.SecondaryInk : palette.Ink, 26, detail ? Px(10) : 0);

        void AddFullRow(string text, Color color, int height, Font font = null)
        {
            var label = Cell(text, color, ContentAlignment.MiddleLeft);
            if (font != null) label.Font = font;
            card.Controls.Add(label, 0, AddRowHeight(height));
            card.SetColumnSpan(label, 3);
        }

        void AddRow(string label, string latest, string total, Color labelColor, Color numberColor, int height, int labelInset = 0)
        {
            int row = AddRowHeight(height);
            var labelCell = Cell(label, labelColor, ContentAlignment.MiddleLeft);
            labelCell.Padding = new Padding(labelInset, 0, 0, 0);
            card.Controls.Add(labelCell, 0, row);
            card.Controls.Add(Cell(latest, numberColor, ContentAlignment.MiddleRight), 1, row);
            card.Controls.Add(Cell(total, numberColor, ContentAlignment.MiddleRight), 2, row);
        }

        int AddRowHeight(int units)
        {
            int pixels = Px(units);
            height += pixels;
            card.RowStyles.Add(new RowStyle(SizeType.Absolute, pixels));
            return card.RowCount++;
        }

        Label Cell(string text, Color color, ContentAlignment alignment) => new Label
        {
            Text = text, AutoEllipsis = true, UseMnemonic = false, Dock = DockStyle.Fill, Margin = Padding.Empty,
            ForeColor = color, TextAlign = alignment, Font = Font
        };
    }

    private static string FormatDraftCloudUsage(long? input, long? output, long? reasoning, long? cachedInput)
    {
        if (input == null && output == null && reasoning == null && cachedInput == null) return "接口未返回 token 用量";
        return $"输入 {input?.ToString("N0") ?? "—"}" + (cachedInput.HasValue ? $"（缓存命中 {cachedInput.Value:N0}）" : "") +
            $" · 输出 {output?.ToString("N0") ?? "—"}" +
            (reasoning.HasValue ? $"（模型推理 {reasoning.Value:N0}）" : "") + " token";
    }
}
