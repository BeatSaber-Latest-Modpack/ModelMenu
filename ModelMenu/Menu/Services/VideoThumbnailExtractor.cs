using IPA.Utilities;
using ModelMenu.Models;
using ModelMenu.Utilities;
using SiraUtil.Logging;
using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Video;
using Object = UnityEngine.Object;

namespace ModelMenu.Menu.Services;

/// <summary>
/// Some ModelSaber thumbnails are short video clips. This grabs a single frame from them
/// using Unity's VideoPlayer and caches the result on disk so each video is only processed once.
/// </summary>
internal class VideoThumbnailExtractor
{
    private readonly SiraLog log;
    private readonly HttpClient httpClient = new() { Timeout = TimeSpan.FromSeconds(30) };

    private const int MaxFrameDimension = 512;
    private const double FrameTimeSeconds = 0.5;
    private static readonly TimeSpan ExtractionTimeout = TimeSpan.FromSeconds(15);

    private VideoThumbnailExtractor(SiraLog log)
    {
        this.log = log;
        httpClient.DefaultRequestHeaders.Add("User-Agent", $"{Plugin.Name}/{Plugin.Version}");
    }

    private static DirectoryInfo CacheDirectory =>
        Directory.CreateDirectory(Path.Combine(Directories.ModData.FullName, "VideoThumbnails"));

    /// <summary>Returns JPG bytes of a frame from the model's video thumbnail, or null on failure.</summary>
    public async Task<byte[]> GetFrameAsync(IModel model, CancellationToken token)
    {
        var cachePath = Path.Combine(CacheDirectory.FullName, $"{model.Hash}.jpg");
        if (File.Exists(cachePath))
        {
            return File.ReadAllBytes(cachePath);
        }

        if (!UnityGame.OnMainThread)
        {
            log.Warn($"Video thumbnail extraction for {model.Name} must start on the main thread");
            return null;
        }

        var tempPath = Path.Combine(Path.GetTempPath(), $"ModelMenu_{model.Hash}{Path.GetExtension(model.ThumbnailUri.AbsolutePath)}");
        try
        {
            using (var response = await httpClient.GetAsync(model.ThumbnailUri, token))
            {
                if (!response.IsSuccessStatusCode)
                {
                    log.Warn($"Could not download video thumbnail for {model.Name}: {response.ReasonPhrase}");
                    return null;
                }
                File.WriteAllBytes(tempPath, await response.Content.ReadAsByteArrayAsync());
            }
            token.ThrowIfCancellationRequested();

            var frame = await CaptureFrameAsync(tempPath, token);
            if (frame is { Length: > 0 })
            {
                File.WriteAllBytes(cachePath, frame);
            }
            return frame;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            log.Warn($"Could not extract a frame from video thumbnail for {model.Name}: {ex.Message}");
            return null;
        }
        finally
        {
            TryDelete(tempPath);
        }
    }

    private static Task<byte[]> CaptureFrameAsync(string videoPath, CancellationToken token)
    {
        var tcs = new TaskCompletionSource<byte[]>();

        var host = new GameObject("ModelMenu VideoThumbnailExtractor") { hideFlags = HideFlags.HideAndDontSave };
        var player = host.AddComponent<VideoPlayer>();
        player.playOnAwake = false;
        player.source = VideoSource.Url;
        player.url = new Uri(videoPath).AbsoluteUri;
        player.renderMode = VideoRenderMode.APIOnly;
        player.audioOutputMode = VideoAudioOutputMode.None;
        player.isLooping = false;
        player.skipOnDrop = true;
        player.sendFrameReadyEvents = true;

        long targetFrame = 0;
        CancellationTokenRegistration registration = default;
        CancellationTokenSource timeout = null;

        void Finish(Action complete)
        {
            if (tcs.Task.IsCompleted) return;
            complete();
            registration.Dispose();
            timeout?.Dispose();
            player.frameReady -= OnFrameReady;
            if (host != null) Object.Destroy(host);
        }

        void OnFrameReady(VideoPlayer source, long frameIndex)
        {
            // frames may be dropped, so take the first one at or past the target
            if (frameIndex < targetFrame) return;
            try
            {
                var frame = ReadFrame(source.texture);
                Finish(() => tcs.TrySetResult(frame));
            }
            catch (Exception ex)
            {
                Finish(() => tcs.TrySetException(ex));
            }
        }

        player.errorReceived += (_, message) => Finish(() => tcs.TrySetException(new Exception(message)));
        player.prepareCompleted += source =>
        {
            // skip ahead a little since clips often start on a black/fade-in frame
            var frameCount = (long)source.frameCount;
            var byTime = (long)(source.frameRate * FrameTimeSeconds);
            targetFrame = frameCount > 0 ? Math.Min(byTime, frameCount / 2) : 0;
            source.Play();
        };
        player.frameReady += OnFrameReady;

        // VideoPlayer callbacks run on the main thread, and so must the cleanup
        var context = SynchronizationContext.Current;
        void OnMainThread(Action action)
        {
            if (context is null) action();
            else context.Post(_ => action(), null);
        }

        registration = token.Register(() => OnMainThread(() => Finish(() => tcs.TrySetCanceled())));
        timeout = new CancellationTokenSource(ExtractionTimeout);
        timeout.Token.Register(() => OnMainThread(() => Finish(() => tcs.TrySetException(new TimeoutException("Timed out waiting for a video frame")))));

        player.Prepare();
        return tcs.Task;
    }

    private static byte[] ReadFrame(Texture source)
    {
        if (source == null) throw new InvalidOperationException("Video produced no frame texture");

        var scale = Math.Min(1f, (float)MaxFrameDimension / Math.Max(source.width, source.height));
        var width = Math.Max(1, Mathf.RoundToInt(source.width * scale));
        var height = Math.Max(1, Mathf.RoundToInt(source.height * scale));

        var renderTexture = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32);
        var previousActive = RenderTexture.active;
        var readable = new Texture2D(width, height, TextureFormat.RGB24, false);
        try
        {
            Graphics.Blit(source, renderTexture);
            RenderTexture.active = renderTexture;
            readable.ReadPixels(new Rect(0, 0, width, height), 0, 0);
            readable.Apply();
            return readable.EncodeToJPG(90);
        }
        finally
        {
            RenderTexture.active = previousActive;
            RenderTexture.ReleaseTemporary(renderTexture);
            Object.Destroy(readable);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // the player may still hold the file briefly; it lives in temp so leaving it is harmless
        }
    }
}
