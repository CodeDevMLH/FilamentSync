using Android.Content;
using Android.Media;
using BambuMan.Shared.Interfaces;
using BambuMan.UI.Settings;
using Microsoft.Extensions.Logging;
using Stream = Android.Media.Stream;

namespace BambuMan.Implementations
{
    public class AndroidToneGenerator : IToneGenerator, IDisposable
    {
        private readonly ILogger<AndroidToneGenerator> logger;
        private readonly Lazy<ToneGenerator?> toneGenerator;
        private readonly Lazy<ToneGenerator?> toneSystemGenerator;
        private readonly Lazy<ToneGenerator?> errorToneGenerator;

        public AndroidToneGenerator(ILogger<AndroidToneGenerator> logger)
        {
            this.logger = logger;
            toneGenerator = new Lazy<ToneGenerator?>(() => CreateToneGenerator(Stream.Notification));
            toneSystemGenerator = new Lazy<ToneGenerator?>(() => CreateToneGenerator(Stream.System));
            // Use Stream.Notification (not Stream.Alarm!) so Android's Silent / Vibrate mode mutes error tones too.
            errorToneGenerator = new Lazy<ToneGenerator?>(() => CreateToneGenerator(Stream.Notification));
        }

        private static bool ShouldPlaySound()
        {
            if (!SettingsPage.GetSoundOnScan()) return false;

            try
            {
                if (Android.App.Application.Context.GetSystemService(Context.AudioService) is AudioManager audio)
                    return audio.RingerMode == RingerMode.Normal;
            }
            catch
            {
                // Fall back to user setting if AudioManager is unavailable.
            }

            return true;
        }

        private ToneGenerator? CreateToneGenerator(Stream stream)
        {
            try
            {
                return new ToneGenerator(stream, 100);
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Failed to create ToneGenerator for stream {Stream}", stream);
                return null;
            }
        }

        public async Task PlayTone()
        {
            if (!ShouldPlaySound()) return;
            await Task.Run(() => { toneGenerator.Value?.StartTone(Tone.CdmaPip, 20); });
        }

        public async Task PlayToneSuccess()
        {
            if (!ShouldPlaySound()) return;
            await Task.Run(() => { toneGenerator.Value?.StartTone(Tone.CdmaPip, 60); });
        }

        public async Task PlaySystemTone()
        {
            if (!ShouldPlaySound()) return;
            await Task.Run(() => { toneSystemGenerator.Value?.StartTone(Tone.CdmaSoftErrorLite, 20); });
        }

        public async Task PlayAlarmTone()
        {
            if (!ShouldPlaySound()) return;
            await Task.Run(() => { errorToneGenerator.Value?.StartTone(Tone.SupError, 120); });
        }

        public void Dispose()
        {
            if (toneGenerator.IsValueCreated) toneGenerator.Value?.Release();
            if (toneSystemGenerator.IsValueCreated) toneSystemGenerator.Value?.Release();
            if (errorToneGenerator.IsValueCreated) errorToneGenerator.Value?.Release();
        }
    }
}
