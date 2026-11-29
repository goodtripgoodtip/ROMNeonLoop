namespace GameInstaller.WinForms;

public static class InstallerText
{
    public static Label Heading(string text) => new BoldLabel
    {
        Text = text, AutoSize = true, UseMnemonic = false, Margin = new Padding(0, 0, 0, 6)
    };

    public static TableLayoutPanel Group(string title)
    {
        var group = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 1, Margin = new Padding(0, 0, 0, 12),
            Padding = new Padding(0, 8, 0, 2)
        };
        group.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        Add(group, new Panel { Dock = DockStyle.Top, Height = 1, BackColor = InstallerTheme.Divider,
            Margin = new Padding(0, 0, 0, 9) });
        Add(group, Heading(title));
        return group;
    }

    public static void Row(TableLayoutPanel group, string label, string value) =>
        Add(group, new TextRow(label, new Label { Text = value, UseMnemonic = false, AutoSize = true }));

    public static void Field(TableLayoutPanel group, string label, Control field) =>
        Add(group, new TextRow(label, field));

    public static void FitRows(Control container, int width)
    {
        width = Math.Max(1, width);
        foreach (Control child in container.Controls)
        {
            int childWidth = Math.Max(1, width - child.Margin.Horizontal);
            if (child is TextRow row)
                row.Fit(childWidth);
            else if (child is Label { AutoSize: true } label)
                label.MaximumSize = new Size(childWidth, 0);
            else
                FitRows(child, childWidth - child.Padding.Horizontal);
        }
    }

    private static void Add(TableLayoutPanel layout, Control control)
    {
        int row = layout.RowCount++;
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.Controls.Add(control, 0, row);
    }

    private sealed class BoldLabel : Label
    {
        private Font? boldFont;

        protected override void OnParentChanged(EventArgs e)
        {
            base.OnParentChanged(e);
            SetBoldFont();
        }

        protected override void OnParentFontChanged(EventArgs e)
        {
            base.OnParentFontChanged(e);
            SetBoldFont();
        }

        private void SetBoldFont()
        {
            if (Parent == null)
                return;
            var previous = boldFont;
            Font = boldFont = new Font(Parent.Font, FontStyle.Bold);
            previous?.Dispose();
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
                boldFont?.Dispose();
        }
    }

    private sealed class TextRow : TableLayoutPanel
    {
        private readonly Label heading;
        private readonly Control value;
        private int fittedWidth;
        private int fittedFontHeight;

        internal TextRow(string title, Control value)
        {
            this.value = value;
            Dock = DockStyle.Top;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Margin = new Padding(0, 0, 0, 9);
            ColumnCount = RowCount = 2;
            ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 0));
            ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            RowStyles.Add(new RowStyle(SizeType.AutoSize));
            RowStyles.Add(new RowStyle(SizeType.AutoSize));
            heading = Heading(title);
            heading.Margin = new Padding(0, 0, 0, 2);
            value.Margin = Padding.Empty;
            Controls.Add(heading, 0, 0);
            Controls.Add(value, 1, 1);
            Fit(350);
        }

        internal void Fit(int width)
        {
            int fontHeight = Font.Height;
            if (width == fittedWidth && fontHeight == fittedFontHeight)
                return;
            fittedWidth = width;
            fittedFontHeight = fontHeight;
            bool inline = width >= Math.Max(760 * DeviceDpi / 96, fontHeight * 29);
            int indent = inline ? Math.Min(width / 3, fontHeight * 9) : 0;
            int gap = inline ? fontHeight / 2 : 0;
            SuspendLayout();
            MaximumSize = new Size(width, 0);
            ColumnStyles[0].Width = indent;
            SetCellPosition(heading, new TableLayoutPanelCellPosition(inline ? 0 : 1, 0));
            SetCellPosition(value, new TableLayoutPanelCellPosition(1, inline ? 0 : 1));
            heading.MaximumSize = new Size(inline ? indent - gap : width, 0);
            value.MaximumSize = new Size(Math.Max(1, width - indent), 0);
            ResumeLayout();
        }
    }
}
