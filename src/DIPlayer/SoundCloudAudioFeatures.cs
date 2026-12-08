namespace DIPlayer;

// Loudness normalization and crossfade for SoundCloud playback (DSP lives in DIPlayer.Audio).
public partial class MainWindow
{
    /// <summary>Crossfade choices in seconds, in the order of the preferences selector (0 = off).</summary>
    static readonly int[] ScCrossfadeChoices = [0, 2, 4, 6, 8, 12];

    static int ScCrossfadeIndex(int seconds)
    {
        int index = Array.IndexOf(ScCrossfadeChoices, seconds);
        return index >= 0 ? index : 0;
    }

    partial void InitScAudio()
    {
        if (Array.IndexOf(ScCrossfadeChoices, settings.ScCrossfadeSeconds) < 0) settings.ScCrossfadeSeconds = 0;
        player.Normalize = settings.ScNormalize;
        // Read on the player's background threads: repeat-one never crossfades into itself.
        player.CrossfadeSeconds = () => settings.RepeatMode == 2 ? 0 : settings.ScCrossfadeSeconds;
    }
}
