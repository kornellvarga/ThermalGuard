using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Windows.Media.Control;

namespace ThermalGuard
{
    /// <summary>
    /// Pauses what is playing when you leave and plays it again when you are back, through Windows' media
    /// sessions (the play/pause in the volume flyout), so exactly that video is paused and resumed. Runs in its
    /// own short process (ThermalGuard.exe --media pause|resume); the paused ones are noted in a small file.
    /// </summary>
    static class Media
    {
        static string FilePath { get { return Path.Combine(Settings.Folder, "paused-media.txt"); } }

        public static int Run(string verb)
        {
            try { return Work(verb).GetAwaiter().GetResult(); }
            catch { return -1; }
        }

        static async Task<int> Work(string verb)
        {
            var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            var sessions = manager.GetSessions();
            if (verb == "pause")
            {
                var paused = new List<string>();
                foreach (var s in sessions)
                {
                    var info = s.GetPlaybackInfo();
                    if (info == null || info.PlaybackStatus != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing) continue;
                    string key = s.SourceAppUserModelId + "\t" + await Title(s);
                    if (await s.TryPauseAsync()) paused.Add(key);
                }
                Directory.CreateDirectory(Settings.Folder);
                File.WriteAllLines(FilePath, paused);
                return paused.Count;
            }
            if (verb == "resume")
            {
                if (!File.Exists(FilePath)) return 0;
                var wanted = File.ReadAllLines(FilePath).ToList();
                File.Delete(FilePath);
                int resumed = 0;
                foreach (var s in sessions)
                {
                    var info = s.GetPlaybackInfo();
                    if (info == null || info.PlaybackStatus != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused) continue;
                    // Only what was paused on leaving: same app and same title. Something you paused yourself stays paused.
                    if (wanted.Remove(s.SourceAppUserModelId + "\t" + await Title(s)) && await s.TryPlayAsync()) resumed++;
                }
                return resumed;
            }
            return -1;
        }

        static async Task<string> Title(GlobalSystemMediaTransportControlsSession s)
        {
            try { var p = await s.TryGetMediaPropertiesAsync(); return p == null ? "" : p.Title ?? ""; }
            catch { return ""; }
        }
    }
}
