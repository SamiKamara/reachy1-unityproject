using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;

namespace Reachy.ControlApp
{
    public partial class ReachyRuntimeControlUI
    {
        private const float SpeakerVolumeHeaderHeight = 66f;
        private const float SpeakerVolumeThumbWidth = 18f;
        private const int ReadSpeakerLevel = -1;
        private const string SpeakerVolumeHelper = "ReachyControlApp/LocalVoiceAgent/reachy_speaker_volume.py";
        private static readonly Color SpeakerVolumeTrackColor = new Color32(101, 111, 121, 255);
        private static readonly Color SpeakerVolumeFillColor = new Color32(77, 165, 163, 255);
        private static readonly Color SpeakerVolumeThumbColor = new Color32(156, 226, 218, 255);

        private Task<SpeakerVolumeReply> _speakerVolumeTask;
        private string _speakerVolumeHost = string.Empty;
        private int _speakerVolumeRoute;
        private int _speakerVolumeTaskRoute;
        private int _speakerVolumeConfirmed = ReadSpeakerLevel;
        private int _speakerVolumeSent = ReadSpeakerLevel;
        private int? _speakerVolumeQueued;
        private int? _speakerVolumeRetry;
        private float _speakerVolumeSendAt;
        private string _speakerVolumeError;
        private GUIStyle _speakerVolumeTitle;
        private GUIStyle _speakerVolumeThumb;

        [Serializable]
        private sealed class SpeakerVolumeRequest
        {
            public string host, user, password;
            public int level;
        }

        [Serializable]
        private sealed class SpeakerVolumeReply
        {
            public int level;
            public string error;
            public bool missing_ssh_runtime;
        }

        private bool UseReachySpeakerVolume => localAiAgentMirrorTtsToRobotSpeaker && IsRealRobotSessionActive();

        private bool ShowReachySpeakerVolume => UseReachySpeakerVolume &&
            (_activeMenuView == RuntimeMenuView.General || _activeMenuView == RuntimeMenuView.AI ||
             _activeMenuView == RuntimeMenuView.AiModes);

        private void UpdateReachySpeakerVolume()
        {
            string host = UseReachySpeakerVolume ? GetReachyMicrophoneTargetHost() : string.Empty;
            if (!string.Equals(host, _speakerVolumeHost, StringComparison.OrdinalIgnoreCase))
            {
                _speakerVolumeHost = host;
                _speakerVolumeRoute++;
                _speakerVolumeConfirmed = ReadSpeakerLevel;
                _speakerVolumeQueued = string.IsNullOrEmpty(host) ? (int?)null : ReadSpeakerLevel;
                _speakerVolumeRetry = null;
                _speakerVolumeError = null;
                _speakerVolumeSendAt = 0f;
            }

            if (_speakerVolumeTask != null)
            {
                if (!_speakerVolumeTask.IsCompleted)
                    return;

                var reply = _speakerVolumeTask.GetAwaiter().GetResult();
                _speakerVolumeTask = null;
                if (_speakerVolumeTaskRoute == _speakerVolumeRoute)
                {
                    if (string.IsNullOrEmpty(reply.error))
                        _speakerVolumeConfirmed = reply.level;
                    else
                    {
                        _speakerVolumeError = reply.error;
                        _speakerVolumeRetry = _speakerVolumeSent;
                    }
                }
            }

            if (!_speakerVolumeQueued.HasValue || Time.unscaledTime < _speakerVolumeSendAt)
                return;

            _speakerVolumeSent = _speakerVolumeQueued.Value;
            _speakerVolumeQueued = null;
            _speakerVolumeRetry = null;
            _speakerVolumeError = null;
            _speakerVolumeTaskRoute = _speakerVolumeRoute;
            string script = ResolveLocalAssetRelativePath(SpeakerVolumeHelper);
            if (!File.Exists(script))
            {
                _speakerVolumeError = "Reachy volume helper is missing.";
                _speakerVolumeRetry = _speakerVolumeSent;
                return;
            }
            string directory = Path.GetDirectoryName(script);
            var candidates = BuildPythonCommandCandidates(directory, localAiAgentSidecarPythonCommand,
                preferBundledVenvFirst: true, additionalScriptCandidates: null);
            string payload = JsonUtility.ToJson(new SpeakerVolumeRequest
            {
                host = host,
                user = string.IsNullOrWhiteSpace(robotSshUser) ? "reachy" : robotSshUser.Trim(),
                password = robotSshPassword ?? string.Empty,
                level = _speakerVolumeSent
            });
            _speakerVolumeTask = Task.Run(() => RunSpeakerVolumeHelper(script, directory, candidates, payload));
        }

        private static SpeakerVolumeReply RunSpeakerVolumeHelper(
            string script, string directory, List<string> candidates, string payload)
        {
            var arguments = new StringBuilder("-B");
            AppendCommandLineArgument(arguments, script);
            foreach (string python in candidates)
            {
                try
                {
                    using (var process = Process.Start(new ProcessStartInfo
                    {
                        FileName = python,
                        Arguments = arguments.ToString(),
                        WorkingDirectory = directory,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardInput = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    }))
                    {
                        if (process == null)
                            continue;
                        Task<string> output = process.StandardOutput.ReadToEndAsync();
                        _ = process.StandardError.ReadToEndAsync();
                        using (var input = process.StandardInput)
                            input.Write(payload);
                        if (!process.WaitForExit(16000))
                        {
                            process.Kill();
                            return new SpeakerVolumeReply { error = "Reachy speaker volume timed out." };
                        }
                        var reply = JsonUtility.FromJson<SpeakerVolumeReply>(output.GetAwaiter().GetResult());
                        if (process.ExitCode == 0 && reply != null && !reply.missing_ssh_runtime)
                            return reply;
                    }
                }
                catch (Exception)
                {
                    // A missing Python command or SSH package can fall back to another configured runtime.
                }
            }
            return new SpeakerVolumeReply { error = "Reachy speaker volume helper could not run." };
        }

        private void DrawReachySpeakerVolume(Rect area)
        {
            if (_speakerVolumeTitle == null)
            {
                _speakerVolumeTitle = new GUIStyle(_titleStyle) { alignment = TextAnchor.MiddleCenter, fontSize = 17 };
                _speakerVolumeThumb = new GUIStyle
                {
                    fixedWidth = SpeakerVolumeThumbWidth,
                    fixedHeight = SpeakerVolumeThumbWidth
                };
            }

            GUI.Box(area, GUIContent.none);
            bool requestInProgress = _speakerVolumeTask != null && _speakerVolumeTaskRoute == _speakerVolumeRoute;
            int level = _speakerVolumeQueued ?? (requestInProgress && _speakerVolumeSent >= 0
                ? _speakerVolumeSent : _speakerVolumeConfirmed);
            string heading = level < 0 ? "Reachy speaker volume" : $"Reachy speaker volume  {level}%";
            GUI.Label(new Rect(area.x, area.y + 3f, area.width, 22f), heading, _speakerVolumeTitle);

            if (level >= 0 || _speakerVolumeConfirmed >= 0)
            {
                int shown = level >= 0 ? level : _speakerVolumeConfirmed;
                var slider = new Rect(area.x + 19f, area.y + 27f, area.width - 38f, SpeakerVolumeThumbWidth);
                int next = Mathf.RoundToInt(GUI.HorizontalSlider(slider, shown, 0f, 100f, GUIStyle.none, _speakerVolumeThumb));
                if (Event.current.type == EventType.Repaint)
                {
                    var previousColor = GUI.color;
                    var track = new Rect(slider.x + SpeakerVolumeThumbWidth / 2f, slider.center.y - 3f,
                        slider.width - SpeakerVolumeThumbWidth, 6f);
                    GUI.color = SpeakerVolumeTrackColor;
                    GUI.DrawTexture(track, Texture2D.whiteTexture);
                    track.width *= shown / 100f;
                    GUI.color = SpeakerVolumeFillColor;
                    GUI.DrawTexture(track, Texture2D.whiteTexture);
                    GUI.color = SpeakerVolumeThumbColor;
                    GUI.DrawTexture(new Rect(track.xMax - SpeakerVolumeThumbWidth / 2f, slider.y + 1f,
                        SpeakerVolumeThumbWidth, SpeakerVolumeThumbWidth - 2f), Texture2D.whiteTexture);
                    GUI.color = previousColor;
                }
                if (next != shown)
                {
                    _speakerVolumeQueued = next;
                    _speakerVolumeSendAt = Time.unscaledTime + 0.18f;
                }
            }

            if (_speakerVolumeRetry.HasValue)
            {
                GUI.Label(new Rect(area.x + 10f, area.y + 43f, area.width - 88f, 19f), _speakerVolumeError);
                if (GUI.Button(new Rect(area.xMax - 70f, area.y + 43f, 60f, 19f), "Retry"))
                {
                    _speakerVolumeQueued = _speakerVolumeRetry;
                    _speakerVolumeSendAt = 0f;
                }
            }
            else if (requestInProgress || _speakerVolumeQueued.HasValue)
            {
                GUI.Label(new Rect(area.x + 10f, area.y + 43f, area.width - 20f, 19f),
                    _speakerVolumeConfirmed < 0 ? "Reading Reachy's speaker level…" : "Applying…");
            }
        }
    }
}
