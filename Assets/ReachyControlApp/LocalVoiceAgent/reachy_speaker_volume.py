"""Read or set the Reachy ReSpeaker output level over the existing SSH route."""
import json
import os
from pathlib import Path
import re
import subprocess
import sys


RESPEAKER = re.compile(r"respeaker|arrayuac|seeed", re.IGNORECASE)


def command(*args):
    try:
        result = subprocess.run(args, capture_output=True, text=True, timeout=2,
                                env={**os.environ, "LC_ALL": "C"})
    except (OSError, subprocess.TimeoutExpired):
        return ""
    return result.stdout.strip() if result.returncode == 0 else ""


def change(*args):
    result = subprocess.run(args, capture_output=True, timeout=2)
    if result.returncode != 0:
        raise RuntimeError("The speaker rejected the level.")


def pulse_sink(listing, default):
    matches = {}
    for sink in re.split(r"(?m)^Sink #\d+", listing):
        name = re.search(r"(?m)^\s*Name:\s*(\S+)", sink)
        description = re.search(r"(?m)^\s*Description:\s*([^\n]+)", sink)
        if name and RESPEAKER.search(name[1] + " " + (description[1] if description else "")):
            matches[name[1]] = sink
    if default in matches:
        return default, matches[default]
    return next(iter(matches.items())) if len(matches) == 1 else ("", "")


def pulse_level(level):
    info = command("pactl", "info")
    default = re.search(r"(?m)^Default Sink:\s*(\S+)", info)
    name, details = pulse_sink(command("pactl", "list", "sinks"), default[1] if default else "")
    if not name:
        return None
    if level >= 0:
        change("pactl", "set-sink-volume", name, f"{level}%")
        change("pactl", "set-sink-mute", name, "1" if level == 0 else "0")
        _, details = pulse_sink(command("pactl", "list", "sinks"), name)
    if re.search(r"(?m)^\s*Mute:\s*yes\s*$", details):
        return 0
    line = re.search(r"(?m)^\s*Volume:[^\n]+", details)
    return read_percent(line[0] if line else "")


def read_percent(text):
    levels = re.findall(r"(\d+)%", text)
    if not levels:
        raise RuntimeError("The speaker did not report a volume.")
    return min(100, max(map(int, levels)))


def alsa_level(level):
    cards = {card for card, label in re.findall(r"(?m)^card (\d+): (.*)", command("aplay", "-l"))
             if RESPEAKER.search(label)}
    if len(cards) != 1:
        raise RuntimeError("A unique Reachy speaker was not found.")
    card = cards.pop()
    controls = re.findall(r"(?m)^Simple mixer control '([^']+)',(\d+)", command("amixer", "-c", card, "scontrols"))
    for target in ("Speaker", "PCM", "Master", "Playback"):
        for name, index in controls:
            if name != target:
                continue
            control = f"{name},{index}"
            details = command("amixer", "-c", card, "sget", control)
            if "pvolume" not in details:
                continue
            if level >= 0:
                switch = ["mute" if level == 0 else "unmute"] if "pswitch" in details else []
                change("amixer", "-c", card, "sset", control, f"{level}%", *switch)
                details = command("amixer", "-c", card, "sget", control)
            playback = [line for line in details.splitlines() if re.search(r": Playback \d+", line)]
            if playback and all("[off]" in line for line in playback):
                return 0
            return read_percent(" ".join(playback))
    raise RuntimeError("The Reachy speaker has no playback volume control.")


def on_robot(level):
    if not -1 <= level <= 100:
        raise ValueError("Invalid speaker level.")
    current = pulse_level(level)
    return alsa_level(level) if current is None else current


def run_remote(request):
    try:
        import paramiko  # noqa: F401
    except ImportError:
        return {"missing_ssh_runtime": True}
    from local_voice_agent_sidecar import connect_reachy_ssh

    level = int(request["level"])
    if not -1 <= level <= 100:
        raise ValueError("Invalid speaker level.")
    with connect_reachy_ssh(request["host"], 22, request["user"], request["password"]) as client:
        stdin, output, _ = client.exec_command(f"python3 - on-robot {level}", timeout=8)
        stdin.write(Path(__file__).read_bytes())
        stdin.flush()
        stdin.channel.shutdown_write()
        reply = json.loads(output.read(1024))
        if output.channel.recv_exit_status() != 0:
            return {"error": "Reachy could not read or set its speaker volume."}
        return reply


if __name__ == "__main__":
    try:
        if len(sys.argv) > 1 and sys.argv[1] == "on-robot":
            result = {"level": on_robot(int(sys.argv[2]))}
        else:
            result = run_remote(json.load(sys.stdin))
    except Exception:
        # Standard responses keep remote diagnostics and credentials out of the app log.
        result = {"error": "Reachy speaker volume is unavailable."}
    print(json.dumps(result), flush=True)
