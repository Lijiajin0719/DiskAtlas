using System.IO.Pipes;
using System.Text;

namespace DiskAtlas.Infra;

/// <summary>Commands a second instance forwards to the running one.</summary>
public enum InstanceCommandKind
{
    /// <summary>Launched with no arguments: focus the main window.</summary>
    Focus = 0,

    /// <summary><c>--ask "query"</c>: focus the main window and run the query.</summary>
    Search = 1,

    /// <summary><c>--floating</c>: show the floating command panel.</summary>
    Floating = 2,
}

/// <summary>One forwarded command; <see cref="Text"/> is set for Search only.</summary>
public sealed class InstanceCommand
{
    public InstanceCommandKind Kind { get; init; }

    public string? Text { get; init; }

    public static InstanceCommand Focus() => new() { Kind = InstanceCommandKind.Focus };

    public static InstanceCommand Search(string? text) =>
        new() { Kind = InstanceCommandKind.Search, Text = text ?? string.Empty };

    public static InstanceCommand Floating() => new() { Kind = InstanceCommandKind.Floating };

    public override string ToString() => Kind == InstanceCommandKind.Search
        ? $"{Kind}:{Text}"
        : Kind.ToString();
}

/// <summary>Named-pipe channel (DiskAtlas-Cmd-&lt;user&gt;) forwarding commands; failures fall back silently.</summary>
public static class InstanceChannel
{
    public const string PipeNamePrefix = "DiskAtlas-Cmd-";

    private static readonly object Gate = new();
    private static Thread? _serverThread;
    private static CancellationTokenSource? _cts;
    private static Action<InstanceCommand>? _handler;
    private static string? _pipeNameOverride;
    private static string _profileSuffix = "";

    public static string PipeName =>
        _pipeNameOverride ?? PipeNamePrefix + SanitizeUserToken(Environment.UserName) + _profileSuffix;

    internal static string ConfigurePortableProfile(string? directory)
    {
        if (directory is null) return _profileSuffix = "";
        string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)).ToUpperInvariant();
        string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(path)));
        return _profileSuffix = "-" + hash[..16];
    }

    private static string SanitizeUserToken(string user)
    {
        if (string.IsNullOrWhiteSpace(user))
        {
            return "default";
        }

        // Pipe names cannot contain backslash or colon; sanitize anyway.
        var builder = new StringBuilder(user.Length);
        foreach (char c in user)
        {
            builder.Append(c is '\\' or '/' or ':' or '\t' or '\r' or '\n' ? '_' : c);
        }

        return builder.ToString();
    }

    /// <summary>Starts the server; the handler runs on a pipe thread, so UI callers must marshal.</summary>
    public static void Start(Action<InstanceCommand> handler)
    {
        if (handler is null)
        {
            return;
        }

        lock (Gate)
        {
            _handler = handler;
            if (_serverThread is not null)
            {
                return;
            }

            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            var thread = new Thread(() => ServerLoop(token))
            {
                IsBackground = true,
                Name = "DiskAtlas.InstanceChannel",
            };

            try
            {
                thread.Start();
                _serverThread = thread;
                Log.Current.Info((L10n.IsEnglish ? $"Instance pipe started: {PipeName}" : $"实例转交通道已启动：{PipeName}"));
            }
            catch (Exception ex)
            {
                // No server means the second instance falls back to the old message.
                _serverThread = null;
                _cts.Dispose();
                _cts = null;
                Log.Current.Warn(L10n.T("实例转交通道启动失败：", "Could not start the instance pipe: ") + ex.Message);
            }
        }
    }

    public static void Stop()
    {
        Thread? thread;
        CancellationTokenSource? cts;
        lock (Gate)
        {
            thread = _serverThread;
            cts = _cts;
            _serverThread = null;
            _cts = null;
            _handler = null;
        }

        try
        {
            cts?.Cancel();
        }
        catch
        {
        }

        try
        {
            if (thread is not null && thread.IsAlive &&
                !thread.Join(TimeSpan.FromMilliseconds(300)))
            {
                // Background thread: a join timeout does not block shutdown.
            }
        }
        catch
        {
        }

        cts?.Dispose();
    }

    /// <summary>Sends the command; false means nobody is listening and the caller falls back.</summary>
    public static bool TrySend(InstanceCommand command, int timeoutMs = 400)
    {
        if (command is null)
        {
            return false;
        }

        try
        {
            using var client = new NamedPipeClientStream(
                ".", PipeName, PipeDirection.Out, PipeOptions.Asynchronous);
            client.Connect(Math.Max(1, timeoutMs));

            using var writer = new StreamWriter(client, new UTF8Encoding(false)) { AutoFlush = true };
            writer.WriteLine(Serialize(command));
            return true;
        }
        catch (Exception ex)
        {
            Log.Current.Debug(L10n.T("实例转交失败（静默降级）：", "Could not forward to the running instance: ") + ex.Message);
            return false;
        }
    }

    /// <summary>Serializes to the single protocol line <c>kind\ttext</c>.</summary>
    public static string Serialize(InstanceCommand command)
    {
        string kind = command.Kind switch
        {
            InstanceCommandKind.Search => "search",
            InstanceCommandKind.Floating => "floating",
            _ => "focus",
        };

        if (command.Kind != InstanceCommandKind.Search || string.IsNullOrEmpty(command.Text))
        {
            return kind;
        }

        // Single-line protocol: tabs and newlines become spaces.
        string text = command.Text
            .Replace('\t', ' ')
            .Replace('\r', ' ')
            .Replace('\n', ' ');

        return kind + "\t" + text;
    }

    /// <summary>Parses a protocol line; null for empty or unknown input.</summary>
    public static InstanceCommand? Parse(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        string trimmed = line.TrimEnd('\r', '\n');
        int tab = trimmed.IndexOf('\t');
        string kind = tab < 0 ? trimmed : trimmed[..tab];
        string text = tab < 0 ? string.Empty : trimmed[(tab + 1)..];

        return kind.Trim().ToLowerInvariant() switch
        {
            "focus" => InstanceCommand.Focus(),
            "floating" => InstanceCommand.Floating(),
            "search" => InstanceCommand.Search(text),
            _ => null,
        };
    }

    private static void ServerLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var server = new NamedPipeServerStream(
                    PipeName,
                    PipeDirection.In,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous);

                server.WaitForConnectionAsync(token).GetAwaiter().GetResult();

                using (var reader = new StreamReader(server, Encoding.UTF8))
                {
                    string? line = reader.ReadLine();
                    var command = Parse(line);
                    if (command is not null)
                    {
                        var handler = _handler;
                        try
                        {
                            handler?.Invoke(command);
                        }
                        catch (Exception ex)
                        {
                            // One failing command must not kill the channel.
                            Log.Current.Warn(L10n.T("实例命令处理失败：", "Could not handle the instance command: ") + ex.Message);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested)
                {
                    break;
                }

                // Pipe busy or client gone: back off briefly and rebuild; never show UI.
                Log.Current.Debug(L10n.T("实例转交通道异常，稍后重建：", "Instance pipe failed; retrying later: ") + ex.Message);
                try
                {
                    token.WaitHandle.WaitOne(500);
                }
                catch
                {
                    break;
                }
            }
        }
    }

    /// <summary>Test hook: swaps in an isolated pipe name to avoid collisions.</summary>
    internal static void SetPipeNameForTest(string? pipeName)
    {
        lock (Gate)
        {
            StopLocked();
            _pipeNameOverride = pipeName;
        }
    }

    private static void StopLocked()
    {
        try
        {
            _cts?.Cancel();
        }
        catch
        {
        }

        _serverThread = null;
        _cts = null;
        _handler = null;
    }
}
