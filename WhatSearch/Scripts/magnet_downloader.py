"""Magnet downloader: human-readable CLI and JSON Lines subprocess API."""
import argparse
import json
import math
import shutil
import sys
import time
from pathlib import Path


def size(n):
    for unit in ("B", "KiB", "MiB", "GiB", "TiB"):
        if n < 1024 or unit == "TiB":
            return f"{n:.1f} {unit}"
        n /= 1024


def eta(seconds):
    if seconds is None:
        return "--:--:--"
    h, rem = divmod(max(0, int(seconds)), 3600)
    m, s = divmod(rem, 60)
    return f"{h:02d}:{m:02d}:{s:02d}"


def download(magnet, output="downloads", on_event=None, idle_timeout=600, interval=1):
    """Return a terminal event dict; call on_event(dict) for each event.
    idle_timeout=0 disables inactivity timeout. Rates are bytes/sec.
    """
    def emit(event, **data):
        payload = {"event": event, **data}
        if on_event is not None:
            on_event(payload)
        return payload

    name = None
    dest = None
    try:
        if not math.isfinite(idle_timeout) or idle_timeout < 0:
            raise ValueError("idle_timeout must be finite and nonnegative")
        if not math.isfinite(interval) or interval <= 0:
            raise ValueError("interval must be finite and positive")
        if not isinstance(magnet, str) or not magnet.strip().lower().startswith("magnet:?"):
            return emit("error", code="invalid_magnet", message="Expected a magnet:? URI", exit_code=2)
        try:
            import libtorrent as lt
        except ImportError:
            return emit("error", code="missing_dependency",
                        message="Install libtorrent: python -m pip install libtorrent", exit_code=1)
        try:
            params = lt.parse_magnet_uri(magnet.strip())
        except Exception as exc:
            return emit("error", code="invalid_magnet", message=str(exc), exit_code=2)
        dest = Path(output).expanduser().resolve()
        dest.mkdir(parents=True, exist_ok=True)
        session = lt.session({"enable_dht": True, "enable_lsd": True,
                              "enable_upnp": True, "enable_natpmp": True})
        params.save_path = str(dest)
        handle = session.add_torrent(params)
        emit("started", output_dir=str(dest))
        last_activity = time.monotonic()
        previous = (False, 0, None)
        while True:
            s = handle.status()
            if s.errc.value():
                raise RuntimeError(s.errc.message())
            if s.has_metadata:
                name = s.name
                done = int(s.total_wanted_done)
                total = int(s.total_wanted)
                rate = int(s.download_payload_rate)
                if not previous[0] or done > previous[1] or s.state != previous[2]:
                    last_activity = time.monotonic()
                previous = (True, done, s.state)
                if s.is_seeding or s.is_finished:
                    return emit("completed", name=name, output_dir=str(dest),
                                progress=100.0, downloaded_bytes=done, total_bytes=total,
                                exit_code=0)
                emit("progress", state="checking" if s.state == lt.torrent_status.checking_files else "downloading",
                     name=name, progress=round(min(1, max(0, s.progress))*100, 2),
                     downloaded_bytes=done, total_bytes=total,
                     download_bps=rate, upload_bps=int(s.upload_payload_rate),
                     peers=int(s.num_peers),
                     eta_seconds=math.ceil(max(0, total-done)/rate) if rate > 0 else None)
            else:
                emit("progress", state="metadata", name=None, progress=None,
                     downloaded_bytes=None, total_bytes=None,
                     download_bps=int(s.download_payload_rate),
                     upload_bps=int(s.upload_payload_rate), peers=int(s.num_peers), eta_seconds=None)
            if idle_timeout and time.monotonic() - last_activity >= idle_timeout:
                return emit("error", code="idle_timeout", message=f"No download progress for {idle_timeout:g} seconds",
                            name=name, output_dir=str(dest), exit_code=3)
            time.sleep(interval)
    except KeyboardInterrupt:
        return emit("cancelled", name=name, output_dir=str(dest) if dest else None, exit_code=130)
    except Exception as exc:
        return emit("error", code="download_error", message=str(exc),
                    name=name, output_dir=str(dest) if dest else None, exit_code=1)


def json_event(event):
    print(json.dumps(event, ensure_ascii=True, separators=(",", ":")), flush=True)


def human_event(event):
    kind = event["event"]
    if kind == "started":
        print(f'Output: {event["output_dir"]}\nPress Ctrl+C to stop.')
    elif kind == "progress":
        if event["state"] == "metadata":
            line = f'Finding metadata... | Peers: {event["peers"]}'
        else:
            p = event["progress"]
            filled = min(20, int(p / 5))
            bar = "#" * filled + "-" * (20-filled)
            line = (f'[{bar}] {p:6.2f}% | {size(event["downloaded_bytes"])}/{size(event["total_bytes"])} | '
                    f'DL {size(event["download_bps"])}/s | Peers {event["peers"]} | ETA {eta(event["eta_seconds"])}')
        width = max(20, shutil.get_terminal_size((120, 24)).columns - 1)
        print("\r" + line[:width].ljust(width), end="", flush=True)
    elif kind == "completed":
        print(f'\nDownload completed: {event["name"]}')
    elif kind == "cancelled":
        print("\nCancelled. Existing files are retained.")
    elif kind == "error":
        print(f'\nError [{event["code"]}]: {event["message"]}', file=sys.stderr, flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("magnet", nargs="?", help="Magnet URI (quote it)")
    parser.add_argument("-o", "--output", default="downloads")
    parser.add_argument("--json", action="store_true", help="Emit one JSON object per stdout line")
    parser.add_argument("--idle-timeout", type=float, default=600, help="Seconds without progress; 0 disables")
    parser.add_argument("--interval", type=float, default=1, help="Progress update interval in seconds")
    args = parser.parse_args()
    callback = json_event if args.json else human_event
    if args.json and not args.magnet:
        result = {"event": "error", "code": "invalid_magnet", "message": "Magnet required in JSON mode", "exit_code": 2}
        callback(result)
        return 2
    try:
        magnet = args.magnet or input("Magnet URL: ")
    except (EOFError, KeyboardInterrupt):
        return 130
    result = download(magnet, args.output, callback, args.idle_timeout, args.interval)
    return result["exit_code"]


if __name__ == "__main__":
    raise SystemExit(main())
