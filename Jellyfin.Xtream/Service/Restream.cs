// Copyright (C) 2022  Kevin Jilissen

// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.

// You should have received a copy of the GNU General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/>.

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Service;

/// <summary>
/// A live stream implementation that can be restreamed.
/// </summary>
public class Restream : ILiveStream, IDirectStreamProvider, IDisposable
{
    /// <summary>
    /// The global constant for the restream tuner host.
    /// </summary>
    public const string TunerHost = "Xtream-Restream";

    // User-Agent used for streams when none is configured. Most providers accept VLC.
    private const string DefaultUserAgent = "VLC/3.0.20 LibVLC/3.0.20";

    // Stop the restream when no player has asked for data for this long.
    private const long IdleTimeoutMs = 15_000;

    private static readonly HttpStatusCode[] _redirects = [
        HttpStatusCode.Moved,
        HttpStatusCode.MovedPermanently,
        HttpStatusCode.PermanentRedirect,
        HttpStatusCode.Redirect,
    ];

    private readonly WrappedBufferStream _buffer;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _tokenSource;
    private readonly string _url;
    private readonly double _startDelaySeconds;

    private Task? _copyTask;

    /// <summary>
    /// Initializes a new instance of the <see cref="Restream"/> class.
    /// </summary>
    /// <param name="appHost">Instance of the <see cref="IServerApplicationHost"/> interface.</param>
    /// <param name="httpClientFactory">Instance of the <see cref="IHttpClientFactory"/> interface.</param>
    /// <param name="logger">Instance of the <see cref="ILogger"/> interface.</param>
    /// <param name="mediaSource">The media which must be restreamed.</param>
    public Restream(IServerApplicationHost appHost, IHttpClientFactory httpClientFactory, ILogger logger, MediaSourceInfo mediaSource)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        MediaSource = mediaSource;

        var config = Plugin.Instance.Configuration;
        _startDelaySeconds = Math.Clamp(config.StartDelaySeconds, 0, 600);
        int bufferSeconds = Math.Max(config.BufferSeconds, (int)_startDelaySeconds + 15);
        long bytesPerSecond = Math.Clamp(config.BufferMaxBitrateMbps, 1, 100) * 125_000L;
        long size = Math.Clamp(bufferSeconds * bytesPerSecond, 16L * 1024 * 1024, 1024L * 1024 * 1024);
        _buffer = new WrappedBufferStream((int)size);
        _logger.LogInformation(
            "Restream buffer for channel {ChannelId}: {SizeMb} MB ring buffer, start delay {Delay} s.",
            MediaSource.Id,
            size / (1024 * 1024),
            _startDelaySeconds);
        _tokenSource = new CancellationTokenSource();

        OriginalStreamId = MediaSource.Id;
        UniqueId = Guid.NewGuid().ToString();

        _url = MediaSource.Path;
        string path = $"/LiveTv/LiveStreamFiles/{UniqueId}/stream.ts";
        MediaSource.Path = appHost.GetSmartApiUrl(IPAddress.Any) + path;
        MediaSource.EncoderPath = appHost.GetApiUrlForLocalAccess() + path;
        MediaSource.Protocol = MediaProtocol.Http;
    }

    /// <summary>
    /// Gets a value indicating whether this restream has stopped and must not be reused.
    /// </summary>
    public bool IsStopped => _buffer.IsCompleted;

    /// <inheritdoc />
    public int ConsumerCount { get; set; }

    /// <inheritdoc />
    public string OriginalStreamId { get; set; }

    /// <inheritdoc />
    public string TunerHostId => TunerHost;

    /// <inheritdoc />
    public bool EnableStreamSharing => true;

    /// <inheritdoc />
    public MediaSourceInfo MediaSource { get; set; }

    /// <inheritdoc />
    public string UniqueId { get; init; }

    /// <inheritdoc />
    public async Task Open(CancellationToken openCancellationToken)
    {
        if (_copyTask != null)
        {
            _logger.LogWarning("Restream for channel {ChannelId} is already open.", MediaSource.Id);
            return;
        }

        _logger.LogInformation("Starting restream for channel {ChannelId}.", MediaSource.Id);

        // The first connection must succeed, so errors reach the caller.
        Stream first = await ConnectAsync(openCancellationToken).ConfigureAwait(false);
        _copyTask = Task.Run(() => RunAsync(first, _tokenSource.Token), CancellationToken.None);
    }

    /// <inheritdoc />
    public async Task Close()
    {
        if (_copyTask == null)
        {
            throw new ArgumentNullException("copyTask");
        }

        await _tokenSource.CancelAsync().ConfigureAwait(false);
        await _copyTask.ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Stream GetStream()
    {
        if (_copyTask == null)
        {
            _logger.LogWarning("Restream for channel {ChannelId} was not opened.", MediaSource.Id);
            _ = Open(CancellationToken.None);
        }

        _logger.LogInformation("Opening restream {Count} for channel {ChannelId}.", ConsumerCount, MediaSource.Id);
        return new WrappedBufferReadStream(_buffer, _startDelaySeconds);
    }

    private async Task<Stream> ConnectAsync(CancellationToken cancellationToken)
    {
        string channelId = MediaSource.Id;

        // Response stream is disposed manually.
        HttpResponseMessage response = await SendAsync(new Uri(_url), cancellationToken).ConfigureAwait(false);
        _logger.LogDebug("Stream for channel {ChannelId} using url {Url}", channelId, _url);

        // Handle a manual redirect in the case of a HTTPS to HTTP downgrade.
        if (_redirects.Contains(response.StatusCode) && response.Headers.Location != null)
        {
            Uri location = response.Headers.Location.IsAbsoluteUri
                ? response.Headers.Location
                : new Uri(new Uri(_url), response.Headers.Location);
            _logger.LogDebug("Stream for channel {ChannelId} redirected to url {Url}", channelId, location);
            response.Dispose();
            response = await SendAsync(location, cancellationToken).ConfigureAwait(false);
        }

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError(
                "Provider refused stream for channel {ChannelId}: HTTP {Status}. Try another User Agent in the plugin settings, check max connections, or the provider may block data-center IPs.",
                channelId,
                (int)response.StatusCode);
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<HttpResponseMessage> SendAsync(Uri url, CancellationToken cancellationToken)
    {
        // Send the same User-Agent as configured for the plugin (many providers block "Jellyfin-Server").
        string userAgent = Plugin.Instance.Configuration.UserAgent;
        if (string.IsNullOrWhiteSpace(userAgent))
        {
            userAgent = DefaultUserAgent;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        return await _httpClientFactory.CreateClient(NamedClient.Default)
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
    }

#pragma warning disable CA1031 // Reconnect on any upstream error.
    private async Task RunAsync(Stream first, CancellationToken closeToken)
    {
        // Stop when nobody is watching any more, so abandoned channels do not keep (or fight over) provider connections.
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(closeToken);
        CancellationToken token = idleCts.Token;
        _ = Task.Run(
            async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(2000, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    long idle = _buffer.MillisecondsSinceReaderActivity;
                    bool neverRead = idle < 0 && _buffer.AgeMilliseconds > (_startDelaySeconds + 60) * 1000;
                    if (neverRead || idle > IdleTimeoutMs)
                    {
                        _logger.LogInformation("No viewers left on channel {ChannelId}; stopping restream.", MediaSource.Id);
                        await idleCts.CancelAsync().ConfigureAwait(false);
                        return;
                    }
                }
            },
            CancellationToken.None);

        Stream? input = first;
        int failures = 0;

        while (!token.IsCancellationRequested)
        {
            var started = DateTime.UtcNow;
            try
            {
                input ??= await ConnectAsync(token).ConfigureAwait(false);
                await input.CopyToAsync(_buffer, token).ConfigureAwait(false);
                _logger.LogWarning("Upstream for channel {ChannelId} ended; reconnecting.", MediaSource.Id);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Upstream for channel {ChannelId} failed; reconnecting.", MediaSource.Id);
            }
            finally
            {
                if (input != null)
                {
                    await input.DisposeAsync().ConfigureAwait(false);
                    input = null;
                }
            }

            failures = (DateTime.UtcNow - started).TotalSeconds > 30 ? 1 : failures + 1;
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(failures, 5)), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        _buffer.Complete();
        _logger.LogInformation("Restream for channel {ChannelId} stopped.", MediaSource.Id);
    }
#pragma warning restore CA1031

    /// <summary>
    /// Disposes the fields.
    /// </summary>
    /// <param name="disposing">Whether or not to dispose.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            _buffer.Dispose();
            _tokenSource.Dispose();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        // Implement IDisposable.
        // Do not make this method virtual.
        // A derived class should not be able to override this method.
        Dispose(true);
        // This object will be cleaned up by the Dispose method.
        // Therefore, you should call GC.SuppressFinalize to
        // take this object off the finalization queue
        // and prevent finalization code for this object
        // from executing a second time.
        GC.SuppressFinalize(this);
    }
}
