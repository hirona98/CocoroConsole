using NAudio.Wave;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace CocoroConsole.Services
{
    /// <summary>
    /// CocoroShellが起動していない場合に、受信済みWAVをCocoroConsoleで再生する。
    /// </summary>
    public sealed class DirectAudioPlaybackService : IDisposable
    {
        private readonly SemaphoreSlim _playbackSemaphore = new SemaphoreSlim(1, 1);
        private bool _disposed;

        public async Task PlayAsync(byte[] wavBytes, string outputTarget)
        {
            ArgumentNullException.ThrowIfNull(wavBytes);
            if (wavBytes.Length == 0)
            {
                throw new InvalidOperationException("再生するWAVが空です。");
            }

            await _playbackSemaphore.WaitAsync().ConfigureAwait(false);
            try
            {
                using var audioStream = new MemoryStream(wavBytes, writable: false);
                using var reader = new WaveFileReader(audioStream);
                using var output = new WaveOutEvent();
                output.DeviceNumber = outputTarget switch
                {
                    "desktop" => -1, // Windows の既定の出力先
                    "elf_mn1" => FindElfMn1Speaker(),
                    _ => throw new InvalidOperationException($"不明な表示先です ({outputTarget})。")
                };
                var completion = new TaskCompletionSource<object?>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                output.PlaybackStopped += (_, e) =>
                {
                    if (e.Exception != null)
                    {
                        completion.TrySetException(e.Exception);
                    }
                    else
                    {
                        completion.TrySetResult(null);
                    }
                };

                output.Init(reader);
                output.Play();
                await completion.Task.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"直接WAV再生エラー: {ex.Message}");
                throw;
            }
            finally
            {
                _playbackSemaphore.Release();
            }
        }

        // 再接続で番号が変わるため、再生のたびに出力デバイスを特定する。
        private static int FindElfMn1Speaker()
        {
            const string deviceName = "SR Display MN";
            int found = -1;
            int count = WaveOut.DeviceCount;
            for (int i = 0; i < count; i++)
            {
                string name = WaveOut.GetCapabilities(i).ProductName;
                if (!string.Equals(name, deviceName, StringComparison.OrdinalIgnoreCase) &&
                    !name.StartsWith(deviceName + " (", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (found >= 0)
                    throw new InvalidOperationException("ELF-MN1 の音声出力が複数あります。接続を確認してください。");
                found = i;
            }
            if (found < 0)
                throw new InvalidOperationException("ELF-MN1 の音声出力 SR Display MN が見つかりません。");
            return found;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _playbackSemaphore.Dispose();
        }
    }
}
