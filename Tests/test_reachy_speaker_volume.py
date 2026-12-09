import importlib.util
from pathlib import Path
import unittest
from unittest.mock import call, patch


path = Path(__file__).resolve().parents[1] / "Assets/ReachyControlApp/LocalVoiceAgent/reachy_speaker_volume.py"
spec = importlib.util.spec_from_file_location("reachy_speaker_volume", path)
volume = importlib.util.module_from_spec(spec)
spec.loader.exec_module(volume)

PULSE_SINKS = """Sink #1
        Name: hdmi-output
        Description: HDMI Output
        Mute: no
        Volume: front-left: 65536 / 100%
Sink #2
        Name: usb-Seeed
        Description: ReSpeaker
        Mute: no
        Volume: front-left: 32768 / 50%, front-right: 32768 / 50%
"""

ALSA_CARD = "card 2: ArrayUAC10 [ReSpeaker], device 0: USB Audio"
ALSA_CONTROLS = "Simple mixer control 'Mic',0\nSimple mixer control 'Speaker',0"
ALSA_SPEAKER = "Capabilities: pvolume pswitch\nFront Left: Playback 32 [50%] [on]"


class ReachySpeakerVolumeTests(unittest.TestCase):
    def test_pulse_updates_the_reachy_sink_even_with_hdmi_as_default(self):
        muted = PULSE_SINKS.replace("Mute: no\n        Volume: front-left: 32768",
                                  "Mute: yes\n        Volume: front-left: 32768")
        with patch.object(volume, "command", side_effect=["Default Sink: hdmi-output", PULSE_SINKS, muted]), \
                patch.object(volume, "change") as change:
            self.assertEqual(volume.on_robot(0), 0)
            self.assertEqual(change.call_args_list, [
                call("pactl", "set-sink-volume", "usb-Seeed", "0%"),
                call("pactl", "set-sink-mute", "usb-Seeed", "1"),
            ])

    def test_alsa_reads_back_playback_level_and_unmutes_speaker(self):
        updated = ALSA_SPEAKER.replace("[50%]", "[64%]")
        with patch.object(volume, "command", side_effect=["", "", ALSA_CARD, ALSA_CONTROLS, ALSA_SPEAKER, updated]), \
                patch.object(volume, "change") as change:
            self.assertEqual(volume.on_robot(65), 64)
            change.assert_called_once_with("amixer", "-c", "2", "sset", "Speaker,0", "65%", "unmute")

    def test_probe_reads_without_changing_volume(self):
        with patch.object(volume, "command", side_effect=["Default Sink: hdmi-output", PULSE_SINKS]), \
                patch.object(volume, "change") as change:
            self.assertEqual(volume.on_robot(-1), 50)
            change.assert_not_called()

    def test_ambiguous_hardware_cannot_change_volume(self):
        with patch.object(volume, "command", side_effect=["", "", ALSA_CARD + "\n" + ALSA_CARD.replace("card 2", "card 3")]), \
                patch.object(volume, "change") as change:
            with self.assertRaises(RuntimeError):
                volume.on_robot(50)
            change.assert_not_called()
