#!/usr/bin/env python3
"""Plays the phone's role for one conversation turn (docs/link-protocol.md).

    client.py wss://host:8777/ input.wav [reply.wav] [--probe] [--fast]
    client.py wss://host:8777/ [reply.wav] --text "<hebrew>" [--no-tts]   (text turn, test aid, no WAV;
                                                      --no-tts: PC skips speech synthesis, no reply WAV, exit 0)
    client.py wss://host:8777/ --tool <name> '<json input>'      (run one tool directly, test aid)

    client.py wss://host:8777/ --reset                             (clear the conversation history and pending notifies, test aid)
    client.py wss://host:8777/ --listen [seconds]                  (the idle phone's role: wait for one `notify`, ack it)

TLS and token (the PC link is wss:// with a self-signed certificate and a shared token, docs/link-protocol.md):
  --insecure       do not verify the certificate at all
  --pin <sha256>   accept only the server certificate with this SHA-256 (lowercase hex of the DER), no hostname check
  --token <t>      the link token (default: environment SHAMASH_LINK_TOKEN); sent in the first message of every socket

--listen opens a `listen` socket (docs/link-protocol.md, "Notify"), waits up to `seconds` (default 60) for one `notify`, prints
`notify <id> job <n>: <text> (<bytes> audio bytes)`, answers `notify_ack` and exits 0; exit 1 and `error: no notify within N s` on timeout.
--reset prints "reset_ok" (exit 0) or "error: ..." (exit 2). Needs allowTextTurns on the PC.
--tool prints the tool's result (or "error: <message>") to stdout verbatim. Exit 0 on result,
2 on error, 3 on unknown tool. Needs allowTextTurns on the PC.

Streams the WAV (16 kHz mono 16-bit, resampled if needed) as 100 ms frames at real-time pace
(or as fast as possible with --fast), sends `end`, prints every text message with a timestamp,
and writes the reply PCM to reply.wav. Exit code 0 on `done`, 1 on `error`, 2 on protocol trouble.
A `working` keep-alive from the PC is not printed with the rest; it goes to stderr as `working tool find_duplicates 15000ms`
(or `working llm 5000ms`), so a human sees that a long turn is alive. Other message types a client does not know are ignored.
"""
import asyncio
import base64
import contextlib
import hashlib
import json
import os
import ssl
import struct
import sys
import time
import wave

import websockets

FRAME_MS = 100
RATE = 16000

TOKEN = os.environ.get("SHAMASH_LINK_TOKEN", "")
INSECURE = False
PIN: str | None = None


@contextlib.asynccontextmanager
async def connect(url: str):
    """websockets.connect with the --insecure / --pin policy applied for wss:// URLs."""
    kwargs = {"max_size": 1 << 20}
    if url.startswith("wss://"):
        ctx = ssl.create_default_context()
        if INSECURE or PIN:
            ctx.check_hostname = False
            ctx.verify_mode = ssl.CERT_NONE
        kwargs["ssl"] = ctx
    async with websockets.connect(url, **kwargs) as ws:
        if PIN and url.startswith("wss://"):
            der = ws.transport.get_extra_info("ssl_object").getpeercert(binary_form=True)
            got = hashlib.sha256(der).hexdigest()
            if got != PIN.lower():
                await ws.close()
                raise SystemExit(f"error: certificate pin mismatch (server presented sha256 {got})")
        yield ws


def load_pcm(path: str) -> bytes:
    with wave.open(path, "rb") as w:
        rate, ch, width, n = w.getframerate(), w.getnchannels(), w.getsampwidth(), w.getnframes()
        data = w.readframes(n)
    if width != 2:
        raise SystemExit(f"{path}: need 16-bit PCM, got width {width}")
    samples = list(struct.unpack(f"<{len(data)//2}h", data))
    if ch > 1:
        samples = samples[::ch]
    if rate != RATE:  # crude linear resample, fine for a functional test
        ratio = rate / RATE
        out = []
        pos = 0.0
        while pos < len(samples) - 1:
            i = int(pos)
            frac = pos - i
            out.append(int(samples[i] * (1 - frac) + samples[i + 1] * frac))
            pos += ratio
        samples = out
    return struct.pack(f"<{len(samples)}h", *samples)


async def run(url: str, wav_in: str | None, wav_out: str | None, probe: bool, fast: bool, text: str | None = None, no_tts: bool = False) -> int:
    pcm = b"" if text is not None else load_pcm(wav_in)
    frame = RATE * 2 * FRAME_MS // 1000
    t0 = time.monotonic()

    def log(msg: str) -> None:
        print(f"[{time.monotonic() - t0:7.3f}s] {msg}", flush=True)

    reply = bytearray()
    rc = 2
    async with connect(url) as ws:
        hello = {"type": "hello", "token": TOKEN, "sampleRate": RATE, "device": "pclink-client.py"}
        hello["mode"] = "probe" if probe else "conversation"
        if text is not None:
            hello["text"] = text  # needs allowTextTurns on the PC
            if no_tts:
                hello["noTts"] = True
        await ws.send(json.dumps(hello))
        log(f"sent hello {hello['mode']}, {len(pcm) / RATE / 2:.1f} s of audio")

        async def receiver() -> None:
            nonlocal rc
            async for msg in ws:
                if isinstance(msg, bytes):
                    reply.extend(msg)
                    continue
                m = json.loads(msg)
                t = m.get("type")
                if t == "ack":
                    continue
                if t == "working":  # keep-alive from a long tool or model call; a human can watch it on stderr
                    print(f"working {m.get('stage')} " + (f"{m['name']} " if m.get("name") else "") + f"{m.get('ms')}ms", file=sys.stderr, flush=True)
                    continue
                text = m.get("text")
                log(f"<- {t}" + (f": {text}" if text is not None else "") + (f" {m}" if t in ("summary", "error") else ""))
                if t == "done":
                    rc = 0
                elif t == "error":
                    rc = 1

        recv_task = asyncio.create_task(receiver())
        seq = 0
        for off in range(0, len(pcm), frame):
            chunk = pcm[off:off + frame]
            await ws.send(struct.pack(">Iq", seq, int(time.time() * 1000)) + chunk)
            seq += 1
            if not fast:
                await asyncio.sleep(FRAME_MS / 1000)
        await ws.send(json.dumps({"type": "end"}))
        log(f"sent end after {seq} frames")
        try:
            await asyncio.wait_for(recv_task, timeout=180)
        except asyncio.TimeoutError:
            log("timeout waiting for the PC")
    if wav_out and reply:
        with wave.open(wav_out, "wb") as w:
            w.setnchannels(1)
            w.setsampwidth(2)
            w.setframerate(RATE)
            w.writeframes(bytes(reply))
        log(f"reply audio: {len(reply)} bytes = {len(reply) / RATE / 2:.2f} s -> {wav_out}")
    elif not probe and not no_tts:
        log(f"reply audio: {len(reply)} bytes")
    return rc


async def run_reset(url: str) -> int:
    async with connect(url) as ws:
        await ws.send(json.dumps({"type": "reset", "token": TOKEN}))
        try:
            m = json.loads(await asyncio.wait_for(ws.recv(), timeout=15))
        except (asyncio.TimeoutError, websockets.ConnectionClosed):
            print("error: no reply (is allowTextTurns on, and is the PC build new enough?)")
            return 2
    if m.get("type") == "reset_ok":
        print("reset_ok")
        return 0
    print(f"error: {m.get('error') or m.get('message') or m}")
    return 2


async def run_listen(url: str, seconds: float) -> int:
    async with connect(url) as ws:
        await ws.send(json.dumps({"type": "hello", "token": TOKEN, "mode": "listen", "device": "pclink-client.py"}))
        loop = asyncio.get_running_loop()
        end = loop.time() + seconds
        while True:
            left = end - loop.time()
            if left <= 0:
                print(f"error: no notify within {seconds:g} s")
                return 1
            try:
                msg = await asyncio.wait_for(ws.recv(), timeout=left)
            except asyncio.TimeoutError:
                print(f"error: no notify within {seconds:g} s")
                return 1
            except websockets.ConnectionClosed:
                print("error: the PC closed the listen socket")
                return 2
            if isinstance(msg, bytes):
                continue
            m = json.loads(msg)
            if m.get("type") != "notify":
                continue
            audio = len(base64.b64decode(m["audio"])) if m.get("audio") else 0
            print(f"notify {m.get('id')} job {m.get('jobId')}: {m.get('text')} ({audio} audio bytes)", flush=True)
            await ws.send(json.dumps({"type": "notify_ack", "id": m.get("id")}))
            await asyncio.sleep(0.5)  # let the PC read the ack before the socket closes
            return 0


async def run_tool(url: str, name: str, raw_input: str) -> int:
    try:
        tool_input = json.loads(raw_input)
    except json.JSONDecodeError as e:
        print(f"error: input is not JSON: {e}")
        return 2
    async with connect(url) as ws:
        await ws.send(json.dumps({"type": "tool", "token": TOKEN, "name": name, "input": tool_input}))
        try:
            while True:  # a `working` keep-alive is not the answer
                m = json.loads(await asyncio.wait_for(ws.recv(), timeout=60))
                if m.get("type") != "working":
                    break
        except (asyncio.TimeoutError, websockets.ConnectionClosed):
            print("error: no reply (is allowTextTurns on?)")
            return 2
    if "result" in m:
        sys.stdout.write(m["result"])
        if not m["result"].endswith("\n"):
            sys.stdout.write("\n")
        return 0
    err = m.get("error") or (f"{m.get('stage')}: {m.get('message')}" if m.get("type") == "error" else "unknown error")
    print(f"error: {err}")
    return 3 if err.startswith("unknown tool") else 2


if __name__ == "__main__":
    argv = sys.argv[1:]
    if "--insecure" in argv:
        INSECURE = True
        argv.remove("--insecure")
    for flag in ("--pin", "--token"):
        if flag in argv:
            i = argv.index(flag)
            if i + 1 >= len(argv):
                raise SystemExit(__doc__)
            if flag == "--pin":
                PIN = argv[i + 1]
            else:
                TOKEN = argv[i + 1]
            del argv[i:i + 2]
    if "--listen" in argv:
        i = argv.index("--listen")
        secs = 60.0
        if i + 1 < len(argv) and not argv[i + 1].startswith("--"):
            secs = float(argv[i + 1])
            del argv[i + 1]
        del argv[i]
        sys.exit(asyncio.run(run_listen(argv[0], secs)))
    if "--reset" in argv:
        sys.exit(asyncio.run(run_reset(argv[0])))
    if "--tool" in argv:
        i = argv.index("--tool")
        if i == 0 or i + 2 >= len(argv):
            raise SystemExit(__doc__)
        sys.exit(asyncio.run(run_tool(argv[0], argv[i + 1], argv[i + 2])))
    text = None
    if "--text" in argv:
        i = argv.index("--text")
        if i + 1 >= len(argv):
            raise SystemExit(__doc__)
        text = argv[i + 1]
        del argv[i:i + 2]
    args = [a for a in argv if not a.startswith("--")]
    if text is not None:
        args.insert(1, None)  # no input WAV
    if len(args) < 2:
        raise SystemExit(__doc__)
    sys.exit(asyncio.run(run(args[0], args[1], args[2] if len(args) > 2 else None,
                             "--probe" in argv, "--fast" in argv, text, "--no-tts" in argv)))
