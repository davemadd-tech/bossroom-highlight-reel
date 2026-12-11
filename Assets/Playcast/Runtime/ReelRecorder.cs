// Offline frame + audio capture for making the reel's preview video (desktop builds only).
// Locks the game clock to a fixed frame rate, so slow rendering (e.g. software GL on a server)
// still produces smooth, real-speed video. Frames are JPEGs, audio is a float WAV.

using System.Collections;
using System.IO;
using Unity.Collections;
using UnityEngine;

namespace Playcast
{
    public class ReelRecorder : MonoBehaviour
    {
        string m_Dir;
        int m_Fps;
        bool m_Recording;
        int m_Frame;
        FileStream m_Audio;
        long m_AudioSamples;
        int m_Channels = 2;
        float m_QuitAt = -1f;

        public void Init(string dir, int fps)
        {
            m_Dir = dir; m_Fps = fps;
            Directory.CreateDirectory(Path.Combine(m_Dir, "frames"));
            Time.captureFramerate = fps;
            PlaycastPlayable.ClockStepOverride = 1f / fps;   // fixed game clock from boot, so menus and loading run deterministically
            Application.runInBackground = true;
        }

        public void Begin()
        {
            if (m_Recording) return;
            m_Recording = true;
            m_Channels = AudioSettings.speakerMode == AudioSpeakerMode.Mono ? 1 : 2;
            try
            {
                m_Audio = new FileStream(Path.Combine(m_Dir, "audio.f32"), FileMode.Create);
                AudioRenderer.Start();
            }
            catch (System.Exception e) { Debug.LogWarning("ReelRecorder audio off: " + e.Message); m_Audio = null; }
            StartCoroutine(Capture());
            Debug.Log("REEL_EVENT record_start");
        }

        public void FinishAfter(float gameSeconds)
        {
            if (m_QuitAt < 0f) m_QuitAt = m_Frame + gameSeconds * m_Fps;
        }

        IEnumerator Capture()
        {
            var eof = new WaitForEndOfFrame();
            while (true)
            {
                yield return eof;
                var tex = ScreenCapture.CaptureScreenshotAsTexture();
                File.WriteAllBytes(Path.Combine(m_Dir, "frames", $"f{m_Frame:D6}.jpg"), tex.EncodeToJPG(93));
                Destroy(tex);

                if (m_Audio != null)
                {
                    int n = AudioRenderer.GetSampleCountForCaptureFrame();
                    if (n > 0)
                    {
                        var buf = new NativeArray<float>(n * m_Channels, Allocator.Temp);
                        if (AudioRenderer.Render(buf))
                        {
                            var bytes = new byte[buf.Length * 4];
                            System.Buffer.BlockCopy(buf.ToArray(), 0, bytes, 0, bytes.Length);
                            m_Audio.Write(bytes, 0, bytes.Length);
                            m_AudioSamples += n;
                        }
                        buf.Dispose();
                    }
                }

                m_Frame++;
                if (m_Frame % 300 == 0) Debug.Log($"REEL_EVENT record_progress frames={m_Frame}");
                if (m_QuitAt > 0 && m_Frame >= m_QuitAt) break;
            }
            if (m_Audio != null)
            {
                AudioRenderer.Stop();
                m_Audio.Close();
                File.WriteAllText(Path.Combine(m_Dir, "audio.txt"), $"rate={AudioSettings.outputSampleRate} channels={m_Channels} samples={m_AudioSamples}");
            }
            File.WriteAllText(Path.Combine(m_Dir, "done.txt"), $"frames={m_Frame} fps={m_Fps}");
            Debug.Log($"REEL_EVENT record_done frames={m_Frame}");
            Application.Quit(0);
        }
    }
}
