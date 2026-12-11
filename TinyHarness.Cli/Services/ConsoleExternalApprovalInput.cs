using System.Text;

namespace TinyHarness.Cli.Services;

/// <summary>
///     <para>为 run 的外部 MCP 确认等待一行。只读取就绪的按键，并由调用方持有 stdin 独占位。</para>
///     <para>Reads one line for run's external MCP confirmation. Reads only ready keys while the caller owns stdin.</para>
/// </summary>
internal sealed class ConsoleExternalApprovalInput(
    TextWriter output, Func<bool>? keyAvailable = null, Func<ConsoleKeyInfo>? readKey = null) : TextReader
{
    private readonly Func<bool>           _keyAvailable = keyAvailable ?? (() => Console.KeyAvailable);
    private readonly Func<ConsoleKeyInfo> _readKey      = readKey ?? (() => Console.ReadKey(intercept : true));

    public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
    {
        var line = new StringBuilder();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ConsoleKeyInfo? key;
            try
            {
                key = _keyAvailable() ? _readKey() : null;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                // 终端已断开或无法读取按键，审批不可用。
                return null;
            }

            if (key is not { } pressed)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25), cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (pressed.Key == ConsoleKey.Enter)
            {
                await output.WriteLineAsync(ReadOnlyMemory<char>.Empty, cancellationToken).ConfigureAwait(false);
                return line.ToString();
            }

            if (line.Length == 0 && pressed.KeyChar is '\u001a' or '\u0004')
            {
                await output.WriteLineAsync(ReadOnlyMemory<char>.Empty, cancellationToken).ConfigureAwait(false);
                return null;
            }

            if (pressed.Key == ConsoleKey.Backspace && line.Length > 0)
            {
                line.Length--;
                await output.WriteAsync("\b \b".AsMemory(), cancellationToken).ConfigureAwait(false);
            }
            else if (!char.IsControl(pressed.KeyChar))
            {
                line.Append(pressed.KeyChar);
                await output.WriteAsync(pressed.KeyChar.ToString().AsMemory(), cancellationToken).ConfigureAwait(false);
            }
        }
    }
}
