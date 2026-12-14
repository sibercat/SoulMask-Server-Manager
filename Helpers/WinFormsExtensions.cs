namespace SoulMaskServerManager.Helpers;

public static class WinFormsExtensions
{
    /// <summary>Invoke on UI thread if required, otherwise call directly.</summary>
    public static void InvokeIfRequired(this Control control, Action action)
    {
        if (control.IsDisposed || control.Disposing) return;
        if (control.InvokeRequired)
        {
            try { control.Invoke(action); }
            catch (ObjectDisposedException) { }
        }
        else
        {
            action();
        }
    }

    /// <summary>Append a timestamped line to the console (works for TextBox and RichTextBox).</summary>
    public static void AppendConsoleLine(this TextBoxBase tb, string message,
        Color? color = null, bool autoScroll = true)
    {
        string timestamp = DateTime.Now.ToString("HH:mm:ss");
        tb.AppendConsoleText($"[{timestamp}] {message}{Environment.NewLine}", autoScroll);
    }

    /// <summary>
    /// Append text as-is (it must end with a newline) — for server log lines,
    /// which carry their own timestamps. Same size cap as AppendConsoleLine.
    /// </summary>
    public static void AppendConsoleText(this TextBoxBase tb, string text, bool autoScroll = true)
    {
        tb.AppendText(text);

        // Keep the buffer from growing unbounded. Check TextLength (cheap) each
        // call — materializing tb.Lines per append is O(buffer) and made long
        // installs progressively slower.
        const int maxChars  = 600_000;
        const int keepChars = 300_000;
        if (tb.TextLength > maxChars)
        {
            string all = tb.Text;
            // Cut on a line boundary just past the overflow point
            int cut = all.IndexOf('\n', all.Length - keepChars);
            if (cut >= 0)
            {
                bool wasReadOnly = tb.ReadOnly;
                tb.ReadOnly = false;
                tb.Select(0, cut + 1);
                tb.SelectedText = "";
                tb.ReadOnly = wasReadOnly;
            }
        }

        if (autoScroll && tb.IsHandleCreated)
        {
            // SB_BOTTOM scrolls to the absolute end. When content fits in the box
            // the scroll range is 0, so this lands at position 0 (top) — no clipping.
            // When content overflows it scrolls to the last line.
            NativeMethods.SendMessage(tb.Handle, NativeMethods.WM_VSCROLL, NativeMethods.SB_BOTTOM, 0);
        }
    }

    /// <summary>
    /// Stops the mouse wheel from changing dropdowns and number boxes under
    /// <paramref name="root"/>; the wheel scrolls the page they sit on instead.
    ///
    /// Windows sends the wheel to whatever control is under the pointer, focused
    /// or not, so scrolling down the Settings tab past the Map box switched the
    /// map — and one notch over a port box moved the port by 3. Nobody noticed
    /// until the next restart loaded a different world.
    /// </summary>
    public static void GuardMouseWheel(Control root)
    {
        foreach (Control c in root.Controls)
        {
            if (c is ComboBox or NumericUpDown)
            {
                c.MouseWheel += OnGuardedMouseWheel;
                // A NumericUpDown's text box gets the wheel itself
                foreach (Control child in c.Controls)
                    child.MouseWheel += OnGuardedMouseWheel;
            }
            else
            {
                GuardMouseWheel(c);
            }
        }
    }

    private static void OnGuardedMouseWheel(object? sender, MouseEventArgs e)
    {
        if (sender is not Control c) return;
        var owner = c as ComboBox ?? c.Parent as ComboBox;
        if (owner is { DroppedDown: true }) return;   // scrolling an open list is intended

        if (e is HandledMouseEventArgs handled) handled.Handled = true;

        // Scroll the nearest scrolling container, as if the control weren't there
        for (Control? p = c.Parent; p != null; p = p.Parent)
        {
            if (p is ScrollableControl { AutoScroll: true, VerticalScroll.Visible: true } scroller)
            {
                // Fractional notches (precision touchpads) still scroll; -1 means "a screen at a time"
                int lines  = SystemInformation.MouseWheelScrollLines > 0 ? SystemInformation.MouseWheelScrollLines : 3;
                int pixels = (int)(-e.Delta / 120.0 * lines * c.Font.Height);
                var pos = scroller.AutoScrollPosition;   // negative while scrolled
                scroller.AutoScrollPosition = new Point(-pos.X, Math.Max(0, -pos.Y + pixels));
                return;
            }
        }
    }

    /// <summary>Classify a console output line (kept for callers that pass color — ignored now).</summary>
    public static Color ClassifyConsoleLine(string line)
    {
        // Color classification is kept for API compatibility but not used with TextBox.
        return Color.FromArgb(204, 204, 204);
    }
}
