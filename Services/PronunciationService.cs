using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using System.Windows.Threading;

namespace LingoDock.Services;

public enum PronunciationPlaybackStatus
{
    Started,
    Superseded,
    Failed
}

public sealed class PronunciationService : IDisposable
{
    private const string LoadFailedMessage = "发音加载失败，请检查网络后重试";
    private const string PlaybackFailedMessage = "发音播放失败，请稍后再试";
    private const int MaxCachedAudioFiles = 160;
    private const long MaxDownloadBytes = 8 * 1024 * 1024;

    private static readonly HttpClient HttpClient = CreateHttpClient();
    private static readonly string CacheDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LingoDock",
        "AudioCache");

    private static readonly string FailureLogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LingoDock",
        "playback.log");

    private readonly SemaphoreSlim _playbackGate = new(1, 1);

    private MediaPlayer? _player;
    private DispatcherTimer? _releaseTimer;
    private int _requestVersion;
    private bool _disposed;

    public event EventHandler<string>? PlaybackFailed;

    public async Task<PronunciationPlaybackStatus> PlayAsync(
        string? audioUrl,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(audioUrl) || _disposed)
        {
            return PronunciationPlaybackStatus.Failed;
        }

        var requestVersion = Interlocked.Increment(ref _requestVersion);
        var hasGate = false;
        try
        {
            await _playbackGate.WaitAsync(cancellationToken).ConfigureAwait(true);
            hasGate = true;
            if (_disposed || requestVersion != Volatile.Read(ref _requestVersion))
            {
                return PronunciationPlaybackStatus.Superseded;
            }

            string localPath;
            try
            {
                localPath = await GetOrDownloadAudioAsync(audioUrl.Trim(), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return PronunciationPlaybackStatus.Superseded;
            }
            catch (Exception ex)
            {
                WriteFailureLog(ex.ToString());
                PlaybackFailed?.Invoke(this, LoadFailedMessage);
                return PronunciationPlaybackStatus.Failed;
            }

            if (_disposed || requestVersion != Volatile.Read(ref _requestVersion))
            {
                return PronunciationPlaybackStatus.Superseded;
            }

            try
            {
                _releaseTimer?.Stop();
                var player = EnsurePlayer();
                player.Stop();
                player.Open(new Uri(localPath, UriKind.Absolute));
                player.Play();
                return PronunciationPlaybackStatus.Started;
            }
            catch (Exception ex)
            {
                WriteFailureLog(ex.ToString());
                PlaybackFailed?.Invoke(this, PlaybackFailedMessage);
                return PronunciationPlaybackStatus.Failed;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return PronunciationPlaybackStatus.Superseded;
        }
        finally
        {
            if (hasGate)
            {
                _playbackGate.Release();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Interlocked.Increment(ref _requestVersion);
        ReleasePlayer();
    }

    public void ReleaseIdleResources()
    {
        ReleasePlayer();
    }

    private MediaPlayer EnsurePlayer()
    {
        if (_player is not null)
        {
            return _player;
        }

        var player = new MediaPlayer();
        player.MediaFailed += Player_MediaFailed;
        player.MediaEnded += Player_MediaEnded;
        _player = player;
        return player;
    }

    private void Player_MediaFailed(object? sender, ExceptionEventArgs args)
    {
        var error = args.ErrorException?.Message ?? "未知播放错误";
        WriteFailureLog(error);
        PlaybackFailed?.Invoke(this, PlaybackFailedMessage);
        SchedulePlayerRelease();
    }

    private void Player_MediaEnded(object? sender, EventArgs args)
    {
        SchedulePlayerRelease();
    }

    private void SchedulePlayerRelease()
    {
        if (_disposed)
        {
            return;
        }

        if (_releaseTimer is null)
        {
            _releaseTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(4)
            };
            _releaseTimer.Tick += ReleaseTimer_Tick;
        }

        _releaseTimer.Stop();
        _releaseTimer.Start();
    }

    private void ReleaseTimer_Tick(object? sender, EventArgs args)
    {
        _releaseTimer?.Stop();
        ReleasePlayer();
    }

    private void ReleasePlayer()
    {
        _releaseTimer?.Stop();
        if (_player is null)
        {
            return;
        }

        _player.MediaFailed -= Player_MediaFailed;
        _player.MediaEnded -= Player_MediaEnded;
        try
        {
            _player.Stop();
            _player.Close();
        }
        catch
        {
            // The media pipeline may already have been released by Windows.
        }

        _player = null;
    }

    private static async Task<string> GetOrDownloadAudioAsync(
        string audioUrl,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(audioUrl, UriKind.Absolute, out var audioUri))
        {
            throw new InvalidDataException("发音地址格式不正确。");
        }

        if (audioUri.IsFile)
        {
            if (File.Exists(audioUri.LocalPath))
            {
                return audioUri.LocalPath;
            }

            throw new FileNotFoundException("本地发音文件不存在。", audioUri.LocalPath);
        }

        if (audioUri.Scheme != Uri.UriSchemeHttp && audioUri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidDataException("发音地址只支持 HTTP、HTTPS 或本地文件。");
        }

        Directory.CreateDirectory(CacheDirectory);
        var cacheKey = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(audioUrl))).ToLowerInvariant();
        var cachePath = Path.Combine(CacheDirectory, cacheKey + ".mp3");
        if (File.Exists(cachePath) && new FileInfo(cachePath).Length > 0)
        {
            return cachePath;
        }

        using var response = await HttpClient.GetAsync(
            audioUri,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        response.EnsureSuccessStatusCode();

        var contentLength = response.Content.Headers.ContentLength;
        if (contentLength is > MaxDownloadBytes)
        {
            throw new InvalidDataException("发音文件过大。");
        }

        var temporaryPath = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var input = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var output = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             64 * 1024,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[64 * 1024];
                long totalBytes = 0;
                int read;
                while ((read = await input.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    totalBytes += read;
                    if (totalBytes > MaxDownloadBytes)
                    {
                        throw new InvalidDataException("发音文件过大。");
                    }

                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
            }

            var audioInfo = new FileInfo(temporaryPath);
            if (audioInfo.Length < 256 || !HasAudioHeader(temporaryPath))
            {
                throw new InvalidDataException("服务器返回的不是有效音频。");
            }

            File.Move(temporaryPath, cachePath, overwrite: true);
            PruneCache();
            return cachePath;
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch
                {
                    // A leftover temporary file is harmless.
                }
            }
        }
    }

    private static bool HasAudioHeader(string path)
    {
        Span<byte> header = stackalloc byte[12];
        using var stream = File.OpenRead(path);
        var read = stream.Read(header);
        if (read < 4)
        {
            return false;
        }

        var isMp3 = (header[0] == 'I' && header[1] == 'D' && header[2] == '3')
                    || (header[0] == 0xFF && (header[1] & 0xE0) == 0xE0);
        var isWav = header[0] == 'R' && header[1] == 'I' && header[2] == 'F' && header[3] == 'F';
        var isOgg = header[0] == 'O' && header[1] == 'g' && header[2] == 'g' && header[3] == 'S';
        var isFlac = header[0] == 'f' && header[1] == 'L' && header[2] == 'a' && header[3] == 'C';
        var isM4a = read >= 8
                    && header[4] == 'f'
                    && header[5] == 't'
                    && header[6] == 'y'
                    && header[7] == 'p';
        return isMp3 || isWav || isOgg || isFlac || isM4a;
    }

    private static void PruneCache()
    {
        try
        {
            var files = new DirectoryInfo(CacheDirectory)
                .GetFiles("*.mp3", SearchOption.TopDirectoryOnly)
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .Skip(MaxCachedAudioFiles);
            foreach (var file in files)
            {
                file.Delete();
            }
        }
        catch
        {
            // Cache maintenance must never block pronunciation.
        }
    }

    private static HttpClient CreateHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.Brotli
                                     | DecompressionMethods.Deflate
                                     | DecompressionMethods.GZip
        };

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(15)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
            + "(KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        client.DefaultRequestHeaders.Referrer = new Uri("https://dict.youdao.com/");
        client.DefaultRequestHeaders.Accept.ParseAdd("audio/mpeg,audio/*;q=0.9,*/*;q=0.1");
        return client;
    }

    private static void WriteFailureLog(string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FailureLogPath)!);
            File.AppendAllText(
                FailureLogPath,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
        }
        catch
        {
            // Diagnostics must never interrupt pronunciation.
        }
    }
}
