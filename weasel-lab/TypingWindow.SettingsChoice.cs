using System;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;

public sealed partial class TypingWindow
{
    private sealed class DraftSettingsChoice : DraftSettingsButton
    {
        private readonly ContextMenuStrip choices;
        private readonly bool cycleWithArrow;
        private string[] options = Array.Empty<string>();
        private int selectedIndex = -1;

        public event EventHandler SelectedIndexChanged;
        public event EventHandler SelectionChangeCommitted;
        public Func<int, bool> OptionIsCloud { get; set; }

        public DraftSettingsChoice(TypingWindow window, bool cloud = true, bool cycleWithArrow = false)
        {
            this.cycleWithArrow = cycleWithArrow;
            VisualStyle = DraftSettingsButtonStyle.Outline;
            Chevron = true;
            Cloud = cloud;
            AccessibleRole = AccessibleRole.ButtonDropDown;
            choices = window.CreateDraftPopupMenu(cloud, minimumWidth: () => Width,
                cloudSource: () => Cloud, modelColors: () => ModelColors);
            choices.Opening += (_, _) =>
            {
                if (OptionIsCloud == null) return;
                for (int i = 0; i < choices.Items.Count; i++)
                    choices.Items[i].Tag = OptionIsCloud(i) ? DraftCloudMenuItemTag : DraftLocalMenuItemTag;
            };
            choices.Opened += (_, _) =>
            {
                Selected = true;
                if (selectedIndex >= 0) choices.Items[selectedIndex].Select();
            };
            choices.Closed += (_, _) => Selected = false;
            ContextMenuStrip = choices;
        }

        public int SelectedIndex
        {
            get => selectedIndex;
            set
            {
                if (value < -1 || value >= options.Length) throw new ArgumentOutOfRangeException(nameof(value));
                int previousIndex = selectedIndex;
                selectedIndex = value;
                Text = value >= 0 ? options[value] : "";
                AccessibleDescription = Text;
                if (previousIndex != value) SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public void SetOptions(string[] labels, int index)
        {
            if (!options.SequenceEqual(labels, StringComparer.Ordinal))
            {
                choices.Close();
                choices.SuspendLayout();
                var previousItems = choices.Items.Cast<ToolStripItem>().ToArray();
                choices.Items.Clear();
                foreach (ToolStripItem item in previousItems) item.Dispose();

                options = (string[])labels.Clone();
                for (int i = 0; i < options.Length; i++)
                {
                    int choiceIndex = i;
                    choices.Items.Add(options[i], null, (_, _) => Choose(choiceIndex));
                }
                choices.ResumeLayout(false);
            }
            SelectedIndex = index;
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            ToggleOptions();
        }

        protected override bool ProcessCmdKey(ref Message message, Keys keyData)
        {
            if (keyData is Keys.F4 or (Keys.Alt | Keys.Down))
            {
                ToggleOptions();
                return true;
            }
            return base.ProcessCmdKey(ref message, keyData);
        }

        protected override bool IsInputKey(Keys keyData)
        {
            Keys key = keyData & Keys.KeyCode;
            return key == Keys.Down || (cycleWithArrow && key is Keys.Up or Keys.Home or Keys.End) ||
                base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (cycleWithArrow && options.Length > 0 && e.KeyCode is Keys.Down or Keys.Up or Keys.Home or Keys.End)
            {
                int index = e.KeyCode switch
                {
                    Keys.Home => 0,
                    Keys.End => options.Length - 1,
                    Keys.Up => Math.Max(0, selectedIndex - 1),
                    _ => Math.Min(options.Length - 1, selectedIndex + 1)
                };
                Choose(index);
                e.SuppressKeyPress = true;
                return;
            }
            if (e.KeyCode == Keys.Down)
            {
                ShowOptions();
                e.SuppressKeyPress = true;
                return;
            }
            base.OnKeyDown(e);
        }

        private void Choose(int index)
        {
            SelectedIndex = index;
            SelectionChangeCommitted?.Invoke(this, EventArgs.Empty);
        }

        private void ToggleOptions()
        {
            if (choices.Visible) choices.Close();
            else ShowOptions();
        }

        private void ShowOptions()
        {
            if (choices.Items.Count > 0 && !choices.Visible)
                choices.Show(this, new Point(0, Height), ToolStripDropDownDirection.BelowRight);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) choices?.Dispose();
            base.Dispose(disposing);
        }
    }
}
