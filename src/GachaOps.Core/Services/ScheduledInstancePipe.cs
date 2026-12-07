using System.Buffers;
using System.IO.Pipes;
using System.Text.Json;

namespace GachaOps.Core.Services;

public static class ScheduledInstancePipe
{
    private const int MaximumMessageBytes = 1024;
    private static readonly byte[] Ack = [1];

    public static async Task<bool> ForwardAsync(string name, ScheduledRequest request, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(timeout.Token);
            var bytes = new ArrayBufferWriter<byte>(128);
            using (var writer = new Utf8JsonWriter(bytes))
            {
                JsonSerializer.Serialize(writer, request, GachaOpsJsonContext.CaseSensitive.ScheduledRequest);
            }
            bytes.GetSpan(1)[0] = (byte)'\n';
            bytes.Advance(1);
            await pipe.WriteAsync(bytes.WrittenMemory, timeout.Token);
            await pipe.FlushAsync(timeout.Token);
            var ack = new byte[1];
            return await pipe.ReadAsync(ack, timeout.Token) == 1 && ack[0] == 1;
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or UnauthorizedAccessException)
        { return false; }
    }

    public static async Task ListenAsync(string name, Action<ScheduledRequest> receive, CancellationToken cancellationToken,
        Action<Exception>? reportError = null)
    {
        var reported = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
                while (!cancellationToken.IsCancellationRequested)
                {
                    await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                    reported = false;
                    try
                    {
                        await ReceiveAsync(pipe, receive, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception error) when (error is IOException or JsonException or OperationCanceledException)
                    {
                        // A disconnected or malformed request does not stop the listener.
                    }
                    if (!pipe.IsConnected) break;
                    try { pipe.Disconnect(); }
                    catch (Exception error) when (error is IOException or InvalidOperationException)
                    {
                        // The peer disconnected before the server could reset this instance.
                        break;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                if (!reported) reportError?.Invoke(error);
                reported = true;
                try { await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            }
        }
    }

    private static async Task ReceiveAsync(NamedPipeServerStream pipe, Action<ScheduledRequest> receive,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        // A length-bounded line avoids waiting for EOF while the sender waits for acknowledgement.
        var bytes = ArrayPool<byte>.Shared.Rent(MaximumMessageBytes);
        try
        {
            var count = 0;
            while (count < MaximumMessageBytes)
            {
                var read = await pipe.ReadAsync(bytes.AsMemory(count, MaximumMessageBytes - count), timeout.Token)
                    .ConfigureAwait(false);
                if (read == 0) return;
                var delimiter = bytes.AsSpan(count, read).IndexOf((byte)'\n');
                if (delimiter < 0)
                {
                    count += read;
                    continue;
                }

                var request = JsonSerializer.Deserialize(bytes.AsSpan(0, count + delimiter),
                    GachaOpsJsonContext.CaseSensitive.ScheduledRequest);
                if (request is not null && ScheduledLaunch.TryTime(request.Time, out _) && !request.Reminder)
                {
                    receive(request);
                    await pipe.WriteAsync(Ack, timeout.Token).ConfigureAwait(false);
                    await pipe.FlushAsync(timeout.Token).ConfigureAwait(false);
                    // The forwarding client closes after reading the ACK.
                    if (delimiter == read - 1)
                        await pipe.ReadAsync(bytes.AsMemory(0, 1), timeout.Token).ConfigureAwait(false);
                }
                return;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(bytes);
        }
    }
}
