using Windows.Media.Control;

namespace NexaLink.NativeMedia;

public sealed record MediaPlaybackInfo(string Title, string Artist, string AppId, bool IsPlaying);

/// <summary>
/// Controls Windows media playback using documented GlobalSystemMediaTransportControlsSessionManager
/// and standard virtual media keys (no arbitrary command execution).
/// </summary>
public sealed class WindowsMediaControlService
{
    private readonly IInputInjector _input;

    public WindowsMediaControlService(IInputInjector input)
    {
        _input = input;
    }

    public async Task<MediaPlaybackInfo?> GetCurrentMediaInfoAsync()
    {
        try
        {
            var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            var session = manager.GetCurrentSession();
            if (session is null) return null;

            var props = await session.TryGetMediaPropertiesAsync();
            var playback = session.GetPlaybackInfo();
            return new MediaPlaybackInfo(
                props?.Title ?? string.Empty,
                props?.Artist ?? string.Empty,
                session.SourceAppUserModelId ?? string.Empty,
                playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing);
        }
        catch
        {
            return null;
        }
    }

    public async Task ExecuteMediaCommandAsync(string action)
    {
        switch (action)
        {
            case "play_pause":
                if (!await TrySessionControlAsync(s => s.TryTogglePlayPauseAsync().AsTask()))
                    TapKey(0xB3); // VK_MEDIA_PLAY_PAUSE
                break;
            case "next":
                if (!await TrySessionControlAsync(s => s.TrySkipNextAsync().AsTask()))
                    TapKey(0xB0); // VK_MEDIA_NEXT_TRACK
                break;
            case "prev":
                if (!await TrySessionControlAsync(s => s.TrySkipPreviousAsync().AsTask()))
                    TapKey(0xB1); // VK_MEDIA_PREV_TRACK
                break;
            case "vol_up":
                TapKey(0xAF); // VK_VOLUME_UP
                break;
            case "vol_down":
                TapKey(0xAE); // VK_VOLUME_DOWN
                break;
            case "mute":
                TapKey(0xAD); // VK_VOLUME_MUTE
                break;
            case "fullscreen":
                TapKey(0x7A); // VK_F11
                break;
        }
    }

    private void TapKey(ushort vk)
    {
        _input.KeyEvent(vk, true);
        _input.KeyEvent(vk, false);
    }

    private static async Task<bool> TrySessionControlAsync(Func<GlobalSystemMediaTransportControlsSession, Task<bool>> op)
    {
        try
        {
            var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            var session = manager.GetCurrentSession();
            if (session is null) return false;
            return await op(session);
        }
        catch
        {
            return false;
        }
    }
}
