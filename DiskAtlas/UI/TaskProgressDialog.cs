namespace DiskAtlas.UI;

/// <summary>Runs the work on a background thread; closes itself on completion, cancel or exception.</summary>
internal sealed class TaskProgressDialog : DeskDialog
{
    private readonly CancellationTokenSource _cts = new();
    private readonly Label _title = new();
    private readonly Label _message = new();
    private readonly ProgressStrip _bar = new();
    private readonly FluentButton _cancel = new();
    private readonly Theme _theme;
    private int _closing;

    private TaskProgressDialog(AppShell shell, string title, string message)
    {
        _theme = shell.Theme;
        Text = title;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        MaximizeBox = false;
        ShowInTaskbar = false;
        BackColor = shell.Theme.Surface;
        ForeColor = shell.Theme.TextPrimary;
        Font = shell.Theme.FontBody;

        _title.Parent = this;
        _title.Text = title;
        _title.Font = shell.Theme.FontSubtitle;
        _title.ForeColor = shell.Theme.TextPrimary;
        _title.BackColor = shell.Theme.Surface;
        _title.UseMnemonic = false;

        _message.Parent = this;
        _message.Text = message;
        _message.Font = shell.Theme.FontCaption;
        _message.ForeColor = shell.Theme.TextSecondary;
        _message.BackColor = shell.Theme.Surface;
        _message.AutoSize = false;
        _message.UseMnemonic = false;

        _bar.Parent = this;
        _bar.ApplyTheme(shell.Theme);

        _cancel.Text = L10n.T("取消", "Cancel");
        _cancel.Parent = this;
        _cancel.Tone = FluentButton.ButtonTone.Neutral;
        DialogStyle.Title(_title, AppIcon.Clock);
        DialogStyle.Layout(this, 520, d =>
        {
            int y = d.Paragraph(_message, d.Heading(_title), 2);
            _bar.SetBounds(d.Left, y + d.Space, d.Span, d.Px(6));
            _cancel.MinimumSize = new Size(d.Px(124), d.Row);
            return d.Buttons(_bar.Bottom + d.Px(16), true, _cancel);
        }, shell.Main?.DeviceDpi);
        _cancel.Click += (_, _) =>
        {
            if (WasCancelled)
            {
                return;
            }

            WasCancelled = true;
            _cancel.Enabled = false;
            _cancel.Text = L10n.T("正在取消…", "Cancelling…");
            _message.Text = L10n.T("已请求取消：当前项完成后停止，已完成的部分会保留并在结果里列出。", "Cancellation requested. The current item will finish, and completed items will remain listed.");
            try
            {
                _cts.Cancel();
            }
            catch
            {
            }
        };
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing && Volatile.Read(ref _closing) == 0)
        {
            e.Cancel = true;
            _cancel.PerformClick();
        }
        base.OnFormClosing(e);
    }

    public bool WasCancelled { get; private set; }

    public CancellationToken Token => _cts.Token;

    public static T? Run<T>(
        AppShell shell,
        IWin32Window? owner,
        string title,
        string message,
        Func<IProgress<(int Done, int Total)>, CancellationToken, T> work,
        out bool cancelled,
        out string? error)
    {
        using var dialog = new TaskProgressDialog(shell, title, message);
        T? outcome = default;
        string? failure = null;

        dialog.Shown += (_, _) =>
        {
            _ = Task.Run(() =>
            {
                var progress = new Progress<(int Done, int Total)>(p => dialog.UpdateProgress(p.Done, p.Total));
                try
                {
                    outcome = work(progress, dialog.Token);
                }
                catch (OperationCanceledException)
                {
                }
                catch (Exception ex)
                {
                    failure = ex.Message;
                }
                finally
                {
                    dialog.Finish();
                }
            });
        };

        dialog.ShowDialog(owner);
        cancelled = dialog.WasCancelled;
        error = failure;
        return outcome;
    }

    private void UpdateProgress(int done, int total)
    {
        if (IsDisposed)
        {
            return;
        }

        if (InvokeRequired)
        {
            try
            {
                BeginInvoke(() => UpdateProgress(done, total));
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }

            return;
        }

        _bar.Value = total <= 0 ? 0 : Math.Clamp((double)done / total, 0, 1);
        if (!WasCancelled)
        {
            _message.Text = total > 0
                ? (L10n.IsEnglish ? $"Processing {done:N0} / {total:N0} items… (can be cancelled)" : $"正在处理 {done:N0} / {total:N0} 项…（可取消）")
                : L10n.T("正在准备…", "Preparing…");
        }
    }

    private void Finish()
    {
        if (IsDisposed || Interlocked.Exchange(ref _closing, 1) == 1)
        {
            return;
        }

        try
        {
            if (InvokeRequired)
            {
                BeginInvoke(() =>
                {
                    DialogResult = WasCancelled ? DialogResult.Cancel : DialogResult.OK;
                    Close();
                });
            }
            else
            {
                DialogResult = WasCancelled ? DialogResult.Cancel : DialogResult.OK;
                Close();
            }
        }
        catch (ObjectDisposedException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _cts.Dispose();
        }

        base.Dispose(disposing);
    }
}

internal sealed class ProgressStrip : Control
{
    private Theme _theme = Theme.Current;
    private double _value;

    public ProgressStrip()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Height = 6;
    }

    public double Value
    {
        get => _value;
        set
        {
            _value = Math.Clamp(value, 0, 1);
            Invalidate();
        }
    }

    public void ApplyTheme(Theme theme)
    {
        _theme = theme;
        BackColor = theme.Surface;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.Clear(_theme.Surface);
        var track = new Rectangle(0, 0, Math.Max(1, Width), Math.Max(3, Height));
        using (var back = new SolidBrush(_theme.SecondarySurface))
        {
            Theme.FillRoundedRectangle(g, back, track, track.Height / 2);
        }

        if (_value > 0)
        {
            int w = Math.Max(track.Height, (int)Math.Round(track.Width * _value));
            using var fill = new SolidBrush(_theme.Primary);
            Theme.FillRoundedRectangle(g, fill, new Rectangle(0, 0, w, track.Height), track.Height / 2);
        }
    }
}
