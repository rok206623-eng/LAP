using System.IO;
using System.Windows.Threading;
using NAudio.Wave;

namespace LAP.APP;

/// <summary>
/// Один аудиоплеер на окно чата (NAudio: Media Foundation для MP3, WaveOut для вывода).
/// Живёт вне ленты сообщений, поэтому перерисовка истории и смена разговора
/// не прерывают воспроизведение.
/// </summary>
public sealed class ChatMusicPlayer : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _timer;
    private readonly List<WeakReference<Action>> _listeners = new();
    private AudioFileReader? _reader;
    private WaveOutEvent? _output;
    private string? _currentPath;
    private bool _isDisposed;
    private bool _isReleasing;

    public ChatMusicPlayer()
    {
        _dispatcher = Dispatcher.CurrentDispatcher;
        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _timer.Tick += OnTimerTick;
    }

    public string? CurrentPath => _currentPath;

    public bool IsPlaying { get; private set; }

    public string? ErrorMessage { get; private set; }

    public TimeSpan Position => _reader?.CurrentTime ?? TimeSpan.Zero;

    public bool HasDuration => _reader is not null;

    public TimeSpan Duration => _reader?.TotalTime ?? TimeSpan.Zero;

    public bool IsActive(string path) =>
        _currentPath is not null &&
        string.Equals(_currentPath, path, StringComparison.OrdinalIgnoreCase);

    /// <summary>Play/Pause для файла; другой файл заменяет текущий.</summary>
    public void Toggle(string filePath)
    {
        if (_isDisposed)
            return;

        if (IsActive(filePath) && ErrorMessage is null)
        {
            if (IsPlaying)
                Pause();
            else
                Play();
            return;
        }

        OpenAndPlay(filePath);
    }

    public void Seek(TimeSpan position)
    {
        if (_reader is null || ErrorMessage is not null)
            return;

        TimeSpan duration = _reader.TotalTime;
        if (position < TimeSpan.Zero)
            position = TimeSpan.Zero;
        if (duration > TimeSpan.Zero && position > duration)
            position = duration;

        try
        {
            _reader.CurrentTime = position;
        }
        catch (Exception ex)
        {
            App.Logger?.Warning("Музыка: не удалось перемотать файл. " + ex.Message);
        }

        Notify();
    }

    public void Stop()
    {
        if (_isDisposed)
            return;

        ReleaseMedia();
        _currentPath = null;
        ErrorMessage = null;
        Notify();
    }

    public void AddListener(Action listener)
    {
        lock (_listeners)
            _listeners.Add(new WeakReference<Action>(listener));
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;

        _isDisposed = true;
        _timer.Stop();
        _timer.Tick -= OnTimerTick;
        ReleaseMedia();

        lock (_listeners)
            _listeners.Clear();
    }

    public static string FormatTime(TimeSpan time)
    {
        if (time < TimeSpan.Zero)
            time = TimeSpan.Zero;

        return time.TotalHours >= 1
            ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{time.Minutes}:{time.Seconds:00}";
    }

    private void OpenAndPlay(string filePath)
    {
        ReleaseMedia();
        _currentPath = filePath;
        ErrorMessage = null;

        if (!File.Exists(filePath))
        {
            ErrorMessage = "Файл недоступен";
            Notify();
            return;
        }

        try
        {
            var reader = new AudioFileReader(filePath);
            var output = new WaveOutEvent { DesiredLatency = 150 };
            output.PlaybackStopped += OnPlaybackStopped;
            try
            {
                output.Init(reader);
            }
            catch
            {
                output.PlaybackStopped -= OnPlaybackStopped;
                output.Dispose();
                reader.Dispose();
                throw;
            }

            _reader = reader;
            _output = output;
            output.Play();
            IsPlaying = true;
            _timer.Start();
        }
        catch (Exception ex)
        {
            ReleaseMedia();
            IsPlaying = false;
            ErrorMessage = "Не удалось воспроизвести файл: файл повреждён или формат не поддерживается";
            App.Logger?.Warning("Музыка: не удалось открыть файл " + filePath + ". " + ex.Message);
        }

        Notify();
    }

    private void Play()
    {
        if (_output is null || ErrorMessage is not null)
            return;

        try
        {
            _output.Play();
            IsPlaying = true;
            _timer.Start();
        }
        catch (Exception ex)
        {
            IsPlaying = false;
            ErrorMessage = "Не удалось воспроизвести файл: файл повреждён или формат не поддерживается";
            App.Logger?.Warning("Музыка: не удалось запустить воспроизведение. " + ex.Message);
        }

        Notify();
    }

    private void Pause()
    {
        if (_output is null || !IsPlaying)
            return;

        try
        {
            _output.Pause();
        }
        catch (Exception ex)
        {
            App.Logger?.Warning("Музыка: не удалось поставить на паузу. " + ex.Message);
        }

        IsPlaying = false;
        _timer.Stop();
        Notify();
    }

    private void ReleaseMedia()
    {
        _timer.Stop();
        IsPlaying = false;
        _isReleasing = true;

        WaveOutEvent? output = _output;
        AudioFileReader? reader = _reader;
        _output = null;
        _reader = null;

        try
        {
            if (output is not null)
            {
                output.PlaybackStopped -= OnPlaybackStopped;
                output.Stop();
                output.Dispose();
            }
        }
        catch (Exception ex)
        {
            App.Logger?.Debug("Музыка: освобождение вывода. " + ex.Message);
        }

        try
        {
            reader?.Dispose();
        }
        catch (Exception ex)
        {
            App.Logger?.Debug("Музыка: освобождение файла. " + ex.Message);
        }

        _isReleasing = false;
    }

    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (_isDisposed || _isReleasing)
            return;

        // Событие приходит не из UI-потока: состояние меняем в диспетчере окна.
        _dispatcher.BeginInvoke(() =>
        {
            if (_isDisposed || _isReleasing || !ReferenceEquals(sender, _output))
                return;

            _timer.Stop();
            IsPlaying = false;

            if (e.Exception is not null)
            {
                ErrorMessage = "Не удалось воспроизвести файл: файл повреждён или формат не поддерживается";
                App.Logger?.Warning("Музыка: ошибка воспроизведения. " + e.Exception.Message);
                ReleaseMedia();
            }
            else
            {
                // Файл доиграл до конца: шкала возвращается в начало.
                try
                {
                    if (_reader is not null)
                        _reader.CurrentTime = TimeSpan.Zero;
                }
                catch (Exception ex)
                {
                    App.Logger?.Debug("Музыка: сброс позиции. " + ex.Message);
                }
            }

            Notify();
        });
    }

    private void OnTimerTick(object? sender, EventArgs e)
    {
        if (IsPlaying)
            Notify();
    }

    private void Notify()
    {
        if (_isDisposed)
            return;

        List<Action>? alive = null;

        lock (_listeners)
        {
            for (int index = _listeners.Count - 1; index >= 0; index--)
            {
                if (!_listeners[index].TryGetTarget(out Action? listener))
                {
                    _listeners.RemoveAt(index);
                    continue;
                }

                (alive ??= new List<Action>()).Add(listener);
            }
        }

        if (alive is null)
            return;

        foreach (Action listener in alive)
        {
            try
            {
                listener();
            }
            catch (Exception)
            {
                // Устаревший элемент интерфейса: остальные представления обновятся.
            }
        }
    }
}
