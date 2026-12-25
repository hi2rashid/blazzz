using System.Threading.Channels;
using Blaze.Google;
using ImageMagick;

namespace Blaze
{
    internal enum PhotoState
    {
        Waiting,
        Downloading,
        Compressing,
        Uploading,
        /// <summary>Google Photos has the copy, with the right size.</summary>
        Confirmed,
        /// <summary>Not signed in: the copy is only in the folder on this PC.</summary>
        SavedOnPc,
        LeftAlone,
        Failed,
        Stopped,
    }

    /// <summary>One photo on its way through a run.</summary>
    internal sealed class RunItem
    {
        public RunItem(PhotoFile file) => File = file;

        /// <summary>Changes once the photo is downloaded.</summary>
        public PhotoFile File { get; internal set; }
        public PhotoState State { get; internal set; }
        /// <summary>0 to 100 within the current state.</summary>
        public double Progress { get; internal set; }
        public long? After { get; internal set; }
        /// <summary>Why it was left alone or failed.</summary>
        public string? Note { get; internal set; }

        public bool IsFinished => State is not (PhotoState.Waiting or PhotoState.Downloading or PhotoState.Compressing or PhotoState.Uploading);
    }

    /// <summary>Puts a finished copy into the person's library, and returns only once it is really there.</summary>
    internal interface IUploader
    {
        /// <summary>Null when unknown.</summary>
        long? FreeBytes { get; }

        /// <summary>Asks again how much is free.</summary>
        Task RefreshAsync(CancellationToken cancellationToken);

        Task<UploadedPhoto> UploadAsync(string path, string fileName, uint width, uint height, IProgress<double> progress, CancellationToken cancellationToken);
    }

    internal enum WaitReason
    {
        None,
        Internet,
        GoogleLimit,
        /// <summary>The only one that needs the person: they have to delete originals.</summary>
        Storage,
    }

    /// <summary>How long to wait before trying again.</summary>
    internal sealed record Waits(TimeSpan Internet, TimeSpan GoogleLimit, TimeSpan Storage);

    internal sealed class StorageFullException : Exception
    {
        public StorageFullException() : base("Your Google storage is full.")
        {
        }
    }

    /// <summary>
    /// Downloads, shrinks and uploads photos batch by batch, with only a few on this PC at any time. The next photo is compressed while one uploads, but uploads go one at
    /// a time, as Google asks. Originals are only read.
    /// </summary>
    internal sealed class BatchRunner
    {
        private readonly QualityPreset _preset;
        private readonly string _folder;
        private readonly History _history;
        private readonly IUploader? _uploader;
        private const int MAX_TRIES = 5;
        private readonly Waits _waits;
        private volatile TaskCompletionSource? _pause;
        private readonly object _reasonLock = new();
        private WaitReason _downloadWaits, _uploadWaits, _reason;

        /// <param name="folder">Where the copies are made; they stay there when there is no uploader.</param>
        /// <param name="uploader">Null = only make the copies.</param>
        public BatchRunner(IReadOnlyList<PhotoFile> photos, int batchSize, QualityPreset preset, string folder, History history, IUploader? uploader, Waits? waits = null)
        {
            Batches = photos.Select(p => new RunItem(p)).Chunk(batchSize).ToList();
            _preset = preset;
            _folder = folder;
            _history = history;
            _uploader = uploader;
            _waits = waits ?? new Waits(TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(1));
        }

        public IReadOnlyList<RunItem[]> Batches { get; }

        /// <summary>Raised on any thread, whenever something about the photo changed.</summary>
        public event Action<RunItem>? Changed;
        public event Action<int>? BatchStarted;
        /// <summary>The run waits and goes on by itself; None once it does.</summary>
        public event Action<WaitReason>? Waiting;

        public bool IsPaused
        {
            get => _pause != null;
            set
            {
                TaskCompletionSource? waiting = _pause;
                _pause = value ? waiting ?? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
                if (value == false)
                {
                    waiting?.TrySetResult();
                }
            }
        }

        public async Task RunAsync(CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(_folder);
            try
            {
                for (int i = 0; i < Batches.Count; i++)
                {
                    BatchStarted?.Invoke(i);
                    await RunBatchAsync(Batches[i], cancellationToken);
                }
            }
            finally
            {
                foreach (RunItem item in Batches.SelectMany(b => b).Where(i => i.IsFinished == false))
                {
                    Set(item, PhotoState.Stopped);
                }
            }
        }

        private async Task RunBatchAsync(RunItem[] batch, CancellationToken cancellationToken)
        {
            using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            Channel<(RunItem Item, string Copy)> ready = Channel.CreateBounded<(RunItem, string)>(1);
            Task compress = CompressAsync(batch, ready.Writer, stop.Token);
            Task upload = UploadAsync(ready.Reader, stop.Token);
            // Either one failing ends the other; the first reason is the one to report.
            Task first = await Task.WhenAny(compress, upload);
            if (first.IsCompletedSuccessfully == false)
            {
                stop.Cancel();
            }

            Task second = first == compress ? upload : compress;
            await second.ContinueWith(_ => { }, TaskScheduler.Default);
            await first;
            await second;
        }

        private async Task CompressAsync(RunItem[] batch, ChannelWriter<(RunItem, string)> ready, CancellationToken cancellationToken)
        {
            try
            {
                foreach (RunItem item in batch)
                {
                    await WhilePausedAsync(cancellationToken);
                    if (item.File.Fetch != null && await DownloadAsync(item, cancellationToken) == false)
                    {
                        continue;
                    }

                    if (_uploader != null && _history.Find(item.File.Hash) is FinishedPhoto earlier)
                    {
                        item.After = earlier.After;
                        DeleteDownload(item);
                        Set(item, PhotoState.LeftAlone, "Already done earlier: see step 04");
                        continue;
                    }

                    Set(item, PhotoState.Compressing);
                    string copy = Path.Combine(_folder, CopyName(item.File));
                    ShrinkResult result = await Task.Run(() => PhotoShrinker.Shrink(item.File.Path, copy, _preset, new Step(this, item)), CancellationToken.None);
                    DeleteDownload(item);
                    if (result.Status != ShrinkStatus.Shrunk)
                    {
                        Set(item, result.Status == ShrinkStatus.LeftAlone ? PhotoState.LeftAlone : PhotoState.Failed, result.Note);
                        continue;
                    }

                    item.After = result.After;
                    if (_uploader == null)
                    {
                        Set(item, PhotoState.SavedOnPc);
                        continue;
                    }

                    Set(item, PhotoState.Uploading);
                    await ready.WriteAsync((item, copy), cancellationToken);
                }
            }
            finally
            {
                ready.Complete();
            }
        }

        /// <summary>
        /// Goes on trying for as long as it is not the photo's fault, so nobody has to watch: without internet, when
        /// Google allows no more for now, and when the storage is full. False when only this photo can't be done.
        /// </summary>
        private async Task<bool> PersistAsync(RunItem item, PhotoState state, Func<Task> work, CancellationToken cancellationToken)
        {
            for (int tries = 1; ; tries++)
            {
                Set(item, state);
                try
                {
                    await work();
                    Report(state, WaitReason.None);
                    return true;
                }
                catch (HttpRequestException e) when (tries < MAX_TRIES || IsOffline(e))
                {
                    await WaitAsync(state, WaitReason.Internet, _waits.Internet, cancellationToken);
                }
                catch (TaskCanceledException) when (cancellationToken.IsCancellationRequested == false && tries < MAX_TRIES)
                {
                    await WaitAsync(state, WaitReason.Internet, _waits.Internet, cancellationToken);
                }
                catch (PhotosApiException e) when (e.IsBusy)
                {
                    await WaitAsync(state, WaitReason.GoogleLimit, _waits.GoogleLimit, cancellationToken);
                }
                catch (StorageFullException)
                {
                    await WaitAsync(state, WaitReason.Storage, _waits.Storage, cancellationToken);
                    await _uploader!.RefreshAsync(cancellationToken);
                }
                catch (Exception e) when (e is HttpRequestException or PhotosApiException or IOException or MagickException
                    || (e is TaskCanceledException && cancellationToken.IsCancellationRequested == false))
                {
                    Report(state, WaitReason.None);
                    Set(item, PhotoState.Failed, e is HttpRequestException ? "The connection to Google broke off" : e is TaskCanceledException ? "Google took too long to answer" : e.Message);
                    return false;
                }
            }
        }

        private static bool IsOffline(HttpRequestException e) =>
            e.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError or HttpRequestError.SecureConnectionError or HttpRequestError.ProxyTunnelError;

        private async Task WaitAsync(PhotoState state, WaitReason reason, TimeSpan time, CancellationToken cancellationToken)
        {
            Report(state, reason);
            await Task.Delay(time, cancellationToken);
            await WhilePausedAsync(cancellationToken);
        }

        /// <summary>Downloading goes on for a moment while an upload waits, which must not look as if the wait were over.</summary>
        private void Report(PhotoState state, WaitReason reason)
        {
            lock (_reasonLock)
            {
                (_downloadWaits, _uploadWaits) = state == PhotoState.Uploading ? (_downloadWaits, reason) : (reason, _uploadWaits);
                WaitReason now = _uploadWaits != WaitReason.None ? _uploadWaits : _downloadWaits;
                if (_reason != now)
                {
                    _reason = now;
                    Waiting?.Invoke(now);
                }
            }
        }

        /// <summary>False when there is nothing to compress.</summary>
        private async Task<bool> DownloadAsync(RunItem item, CancellationToken cancellationToken)
        {
            if (await PersistAsync(item, PhotoState.Downloading, async () => item.File = await item.File.Fetch!(cancellationToken), cancellationToken) == false)
            {
                return false;
            }

            if (item.File.NotYet is string reason)
            {
                DeleteDownload(item);
                Set(item, PhotoState.LeftAlone, reason);
                return false;
            }

            return true;
        }

        private static void DeleteDownload(RunItem item)
        {
            if (item.File.Fetch != null)
            {
                File.Delete(item.File.Path);
            }
        }

        private async Task UploadAsync(ChannelReader<(RunItem Item, string Copy)> ready, CancellationToken cancellationToken)
        {
            await foreach ((RunItem item, string copy) in ready.ReadAllAsync(cancellationToken))
            {
                await WhilePausedAsync(cancellationToken);
                await PersistAsync(item, PhotoState.Uploading, async () =>
                {
                    if (_uploader!.FreeBytes < item.After)
                    {
                        throw new StorageFullException();
                    }

                    MagickImageInfo size = new(copy);
                    UploadedPhoto uploaded = await _uploader.UploadAsync(copy, CloudName(item.File.Name), size.Width, size.Height, new Step(this, item), cancellationToken);
                    _history.Add(new FinishedPhoto(item.File.Name, item.File.Hash, item.File.Size, item.After!.Value, item.File.Taken, DateTime.UtcNow, uploaded.Link) { LocationRemoved = item.File.LocationRemoved, Source = item.File.Source });
                    Set(item, PhotoState.Confirmed);
                }, cancellationToken);
                File.Delete(copy);
            }
        }

        /// <summary>Different from the original's, so the two can't be mixed up when the original is deleted.</summary>
        internal static string CloudName(string name) => Path.GetFileNameWithoutExtension(name) + AppName.COPY_ENDING;

        private static string CopyName(PhotoFile file)
        {
            // Names repeat within a library.
            string safe = string.Concat(CloudName(file.Name).Select(c => c < ' ' || "<>:\"/\\|?*".Contains(c) ? '_' : c));
            return $"{file.Hash[..8]} {safe}";
        }

        private Task WhilePausedAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return _pause?.Task.WaitAsync(cancellationToken) ?? Task.CompletedTask;
        }

        private void Set(RunItem item, PhotoState state, string? note = null)
        {
            (item.Progress, item.Note, item.State) = (0, note, state);
            Changed?.Invoke(item);
        }

        private sealed class Step : IProgress<double>
        {
            private readonly BatchRunner _runner;
            private readonly RunItem _item;

            public Step(BatchRunner runner, RunItem item)
            {
                _runner = runner;
                _item = item;
            }

            public void Report(double value)
            {
                _item.Progress = value;
                _runner.Changed?.Invoke(_item);
            }
        }
    }
}
