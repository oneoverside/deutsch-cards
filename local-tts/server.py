import io
import json
import os
import re
import shutil
import subprocess
import threading
import time
import uuid
from collections import OrderedDict
from datetime import datetime, timezone
from pathlib import Path
from typing import Optional

import numpy as np
import soundfile as sf
import torch
from fastapi import FastAPI, HTTPException, Query, Response
from fastapi.middleware.cors import CORSMiddleware
from fastapi.responses import FileResponse
from pydantic import BaseModel

DEFAULT_MODEL_ID = os.environ.get("QWEN_TTS_MODEL", "Qwen/Qwen3-TTS-12Hz-1.7B-CustomVoice")
HOST = os.environ.get("QWEN_TTS_HOST", "127.0.0.1")
PORT = int(os.environ.get("QWEN_TTS_PORT", "8765"))
MAX_CACHE_ITEMS = 200

BASE_DIR = Path(__file__).resolve().parent
LIBRARY_DIR = BASE_DIR / "library"
LIBRARY_DIR.mkdir(parents=True, exist_ok=True)

AVAILABLE_MODELS = [
    "Qwen/Qwen3-TTS-12Hz-1.7B-CustomVoice",
    "Qwen/Qwen3-TTS-12Hz-0.6B-CustomVoice",
]

FFMPEG_PATH = shutil.which("ffmpeg")

app = FastAPI(title="Local Qwen3-TTS Audiobook Server (German)")


@app.middleware("http")
async def add_cors_and_pna_headers(request, call_next):
    # Разрешает браузеру (Chrome/Edge) обращаться к http://127.0.0.1:8765
    # напрямую даже со страницы GitHub Pages (https://...).
    origin = request.headers.get("origin") or "*"
    req_headers = request.headers.get("access-control-request-headers") or "content-type, authorization"

    if request.method == "OPTIONS":
        resp = Response(status_code=204)
    else:
        resp = await call_next(request)

    resp.headers["Access-Control-Allow-Origin"] = origin
    resp.headers["Vary"] = "Origin"
    resp.headers["Access-Control-Allow-Methods"] = "GET, POST, DELETE, OPTIONS"
    resp.headers["Access-Control-Allow-Headers"] = req_headers
    resp.headers["Access-Control-Allow-Private-Network"] = "true"
    resp.headers["Access-Control-Max-Age"] = "86400"
    return resp


_model_lock = threading.Lock()
_gen_lock = threading.Lock()
_model = None
_loaded_model_id: Optional[str] = None
_loading: bool = False
_load_error: Optional[str] = None
_speakers: list[str] = []
_languages: list[str] = []
_cache: OrderedDict[tuple, bytes] = OrderedDict()

_jobs_lock = threading.Lock()
_jobs: dict[str, dict] = {}


def _detect_device() -> tuple[str, torch.dtype, str]:
    if torch.cuda.is_available():
        gpu_name = torch.cuda.get_device_name(0)
        dtype = torch.bfloat16 if torch.cuda.is_bf16_supported() else torch.float16
        return "cuda:0", dtype, gpu_name
    return "cpu", torch.float32, "CPU"


def _load_model_sync(model_id: str) -> None:
    global _model, _loaded_model_id, _loading, _load_error, _speakers, _languages
    with _model_lock:
        if _model is not None and _loaded_model_id == model_id:
            return
        _loading = True
        _load_error = None
        try:
            from qwen_tts import Qwen3TTSModel

            if _model is not None:
                old_model = _model
                _model = None
                del old_model
                if torch.cuda.is_available():
                    torch.cuda.empty_cache()

            device, dtype, gpu_name = _detect_device()
            print(f"[Qwen3-TTS] Loading {model_id} on {device} ({gpu_name}, {dtype})...", flush=True)
            t0 = time.time()

            kwargs = {"device_map": device, "dtype": dtype}
            try:
                import flash_attn  # noqa: F401
                kwargs["attn_implementation"] = "flash_attention_2"
            except Exception:
                kwargs["attn_implementation"] = "sdpa"

            try:
                loaded = Qwen3TTSModel.from_pretrained(model_id, **kwargs)
            except Exception:
                kwargs.pop("attn_implementation", None)
                loaded = Qwen3TTSModel.from_pretrained(model_id, **kwargs)

            _model = loaded
            _loaded_model_id = model_id
            _cache.clear()

            try:
                _speakers = list(loaded.get_supported_speakers() or [])
            except Exception:
                _speakers = ["ryan", "serena", "aiden", "vivian", "dylan", "eric", "uncle_fu", "ono_anna", "sohee"]
            try:
                _languages = list(loaded.get_supported_languages() or [])
            except Exception:
                _languages = ["german", "english", "russian"]

            print(f"[Qwen3-TTS] Ready in {time.time() - t0:.1f}s! Speakers: {_speakers}", flush=True)
        except Exception as e:
            _load_error = str(e)
            print(f"[Qwen3-TTS] Load error: {e}", flush=True)
            raise
        finally:
            _loading = False


# Лёгкая нормализация немецкого текста перед озвучкой, чтобы Qwen3-TTS
# не сбивался на сокращениях и символах (z. B., d. h., €, %).
_DE_REPLACEMENTS = [
    (re.compile(r"\bz\.\s*B\.", re.IGNORECASE), "zum Beispiel"),
    (re.compile(r"\bd\.\s*h\.", re.IGNORECASE), "das heißt"),
    (re.compile(r"\bu\.\s*a\.", re.IGNORECASE), "unter anderem"),
    (re.compile(r"\busw\.", re.IGNORECASE), "und so weiter"),
    (re.compile(r"\bbzw\.", re.IGNORECASE), "beziehungsweise"),
    (re.compile(r"\bca\.", re.IGNORECASE), "circa"),
    (re.compile(r"\bNr\.", re.IGNORECASE), "Nummer"),
    (re.compile(r"\bStr\.", re.IGNORECASE), "Straße"),
    (re.compile(r"€"), " Euro"),
    (re.compile(r"%"), " Prozent"),
]


def normalize_german_text(text: str) -> str:
    s = text.strip()
    for pat, repl in _DE_REPLACEMENTS:
        s = pat.sub(repl, s)
    s = re.sub(r"\s+", " ", s)
    return s


def _resolve_speaker(requested: Optional[str]) -> str:
    if requested and _speakers:
        for sp in _speakers:
            if sp.lower() == requested.strip().lower():
                return sp
    if requested:
        return requested.strip()
    if _speakers:
        for preferred in ("ryan", "serena", "aiden"):
            for sp in _speakers:
                if sp.lower() == preferred.lower():
                    return sp
        return _speakers[0]
    return "ryan"


def _synthesize_wav_array(text: str, speaker: str, language: str, instruct: str, normalize: bool) -> tuple[np.ndarray, int]:
    clean = normalize_german_text(text) if (normalize and language.lower().startswith("ger")) else text.strip()
    if not clean:
        raise ValueError("Empty text")

    with _gen_lock:
        kwargs = {
            "text": clean,
            "language": language,
            "speaker": speaker,
        }
        if instruct and instruct.strip():
            kwargs["instruct"] = instruct.strip()

        try:
            wavs, sr = _model.generate_custom_voice(**kwargs)
        except TypeError:
            kwargs.pop("instruct", None)
            wavs, sr = _model.generate_custom_voice(**kwargs)

    audio = np.asarray(wavs[0], dtype=np.float32)
    return audio, int(sr)


def _encode_wav(audio: np.ndarray, sr: int) -> bytes:
    buf = io.BytesIO()
    sf.write(buf, audio, sr, format="WAV", subtype="PCM_16")
    return buf.getvalue()


def _save_audio_part(book_dir: Path, part_index: int, audio: np.ndarray, sr: int) -> str:
    """Сохраняет готовую часть в MP3 через ffmpeg (если установлен), иначе в WAV."""
    wav_bytes = _encode_wav(audio, sr)
    if FFMPEG_PATH:
        filename = f"part_{part_index:02d}.mp3"
        out_path = book_dir / filename
        proc = subprocess.run(
            [
                FFMPEG_PATH,
                "-y",
                "-f", "wav",
                "-i", "pipe:0",
                "-codec:a", "libmp3lame",
                "-b:a", "128k",
                "-ar", str(sr),
                "-ac", "1",
                str(out_path),
            ],
            input=wav_bytes,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            check=False,
        )
        if proc.returncode == 0 and out_path.exists() and out_path.stat().st_size > 0:
            return filename
        print(f"[Qwen3-TTS] ffmpeg failed (code {proc.returncode}), falling back to WAV", flush=True)

    filename = f"part_{part_index:02d}.wav"
    (book_dir / filename).write_bytes(wav_bytes)
    return filename


def _write_book_meta(book_dir: Path, meta: dict) -> None:
    tmp = book_dir / "book.json.tmp"
    final = book_dir / "book.json"
    tmp.write_text(json.dumps(meta, ensure_ascii=False, indent=2), encoding="utf-8")
    tmp.replace(final)


def _safe_book_dir(book_id: str) -> Path:
    if not re.fullmatch(r"[A-Za-z0-9_-]{3,80}", book_id):
        raise HTTPException(status_code=400, detail="Invalid book id")
    d = LIBRARY_DIR / book_id
    if not d.exists() or not (d / "book.json").exists():
        raise HTTPException(status_code=404, detail="Audiobook not found")
    return d


class SynthesizeRequest(BaseModel):
    text: str
    speaker: Optional[str] = None
    language: str = "German"
    instruct: str = ""
    normalize: bool = True
    model: Optional[str] = None


class SwitchModelRequest(BaseModel):
    model: str


class ScriptSegment(BaseModel):
    role: str = "Erzähler"
    emotion: str = ""
    text: str


class CastVoiceConfig(BaseModel):
    voice: str = "ryan"
    instruct: str = ""


class GenerateAudiobookRequest(BaseModel):
    title: str
    segments: list[ScriptSegment]
    cast: dict[str, CastVoiceConfig] = {}
    language: str = "German"
    targetMinutes: int = 10
    pauseSameSpeakerMs: int = 320
    pauseSwitchSpeakerMs: int = 520
    normalize: bool = True
    model: Optional[str] = None


def _run_audiobook_job(job_id: str, book_id: str, req: GenerateAudiobookRequest) -> None:
    book_dir = LIBRARY_DIR / book_id
    book_dir.mkdir(parents=True, exist_ok=True)

    target_model = req.model or _loaded_model_id or DEFAULT_MODEL_ID
    t_start = time.time()

    meta = {
        "id": book_id,
        "title": req.title.strip() or "Немецкая аудиокнига",
        "createdAt": datetime.now(timezone.utc).isoformat(),
        "model": target_model,
        "targetMinutes": req.targetMinutes,
        "status": "generating",
        "cast": {k: {"voice": v.voice, "instruct": v.instruct} for k, v in req.cast.items()},
        "parts": [],
    }
    _write_book_meta(book_dir, meta)

    try:
        if _model is None or _loaded_model_id != target_model:
            _load_model_sync(target_model)

        meta["model"] = _loaded_model_id or target_model

        valid_segments = [s for s in req.segments if s.text and s.text.strip()]
        total = len(valid_segments)
        target_sec = max(60, req.targetMinutes * 60) if req.targetMinutes > 0 else 10**9
        pause_same = max(0, min(3000, req.pauseSameSpeakerMs))
        pause_switch = max(0, min(3000, req.pauseSwitchSpeakerMs))

        part_index = 1
        part_chunks: list[np.ndarray] = []
        part_segments_meta: list[dict] = []
        part_cursor_sec = 0.0
        part_sr = 24000
        prev_role: Optional[str] = None

        def flush_part():
            nonlocal part_index, part_chunks, part_segments_meta, part_cursor_sec, prev_role
            if not part_chunks:
                return
            full = np.concatenate(part_chunks) if len(part_chunks) > 1 else part_chunks[0]
            filename = _save_audio_part(book_dir, part_index, full, part_sr)
            part_entry = {
                "index": part_index,
                "filename": filename,
                "durationSec": round(len(full) / float(part_sr), 2),
                "segmentCount": len(part_segments_meta),
                "segments": part_segments_meta,
            }
            meta["parts"].append(part_entry)
            _write_book_meta(book_dir, meta)

            with _jobs_lock:
                _jobs[job_id]["partsReady"] = len(meta["parts"])

            print(f"[Audiobook {book_id}] Saved {filename} ({part_entry['durationSec']:.1f}s, {len(part_segments_meta)} segs)", flush=True)
            part_index += 1
            part_chunks = []
            part_segments_meta = []
            part_cursor_sec = 0.0
            prev_role = None

        for i, seg in enumerate(valid_segments):
            with _jobs_lock:
                if _jobs[job_id]["cancelled"]:
                    meta["status"] = "cancelled"
                    if part_chunks:
                        flush_part()
                    else:
                        _write_book_meta(book_dir, meta)
                    _jobs[job_id]["status"] = "cancelled"
                    return

            role = (seg.role or "Erzähler").strip()
            cast_cfg = req.cast.get(role)
            voice = _resolve_speaker(cast_cfg.voice if cast_cfg else None)
            base_instruct = (cast_cfg.instruct if cast_cfg else "").strip()
            emotion = (seg.emotion or "").strip()

            if base_instruct and emotion:
                full_instruct = f"{base_instruct} Emotion/style for this line: {emotion}."
            elif emotion:
                full_instruct = f"Speak in natural German. Emotion/style: {emotion}."
            else:
                full_instruct = base_instruct

            # Пауза перед репликой (если это не первая реплика в текущем MP3-блоке)
            if part_chunks:
                p_ms = pause_same if (prev_role == role) else pause_switch
                if p_ms > 0:
                    silence = np.zeros(int(part_sr * p_ms / 1000.0), dtype=np.float32)
                    part_chunks.append(silence)
                    part_cursor_sec += len(silence) / float(part_sr)

            audio, sr = _synthesize_wav_array(seg.text, voice, req.language, full_instruct, req.normalize)
            part_sr = sr
            dur = len(audio) / float(sr)
            seg_start = round(part_cursor_sec, 3)
            seg_end = round(part_cursor_sec + dur, 3)

            part_chunks.append(audio)
            part_segments_meta.append({
                "startSec": seg_start,
                "endSec": seg_end,
                "role": role,
                "voice": voice,
                "emotion": emotion,
                "text": seg.text.strip(),
            })
            part_cursor_sec += dur
            prev_role = role

            elapsed = time.time() - t_start
            done = i + 1
            eta = (elapsed / done) * (total - done) if done > 0 else 0.0

            with _jobs_lock:
                _jobs[job_id]["doneSegments"] = done
                _jobs[job_id]["currentPart"] = part_index
                _jobs[job_id]["elapsedSec"] = round(elapsed, 1)
                _jobs[job_id]["etaSec"] = round(eta, 1)

            # Как только набрали ~targetMinutes (например 10 минут), закрываем MP3-блок
            # на границе предложения (не обрывая фразу!) и начинаем следующий блок.
            if part_cursor_sec >= target_sec and done < total:
                flush_part()

        flush_part()
        meta["status"] = "ready"
        meta["totalDurationSec"] = round(sum(p["durationSec"] for p in meta["parts"]), 2)
        _write_book_meta(book_dir, meta)

        with _jobs_lock:
            _jobs[job_id]["status"] = "done"
            _jobs[job_id]["partsReady"] = len(meta["parts"])
            _jobs[job_id]["etaSec"] = 0.0

        print(f"[Audiobook {book_id}] Done! {len(meta['parts'])} part(s), {meta['totalDurationSec']}s total", flush=True)
    except Exception as e:
        print(f"[Audiobook {book_id}] Failed: {e}", flush=True)
        meta["status"] = "error"
        meta["error"] = str(e)
        _write_book_meta(book_dir, meta)
        with _jobs_lock:
            _jobs[job_id]["status"] = "error"
            _jobs[job_id]["error"] = str(e)


@app.on_event("startup")
def _startup_preload():
    threading.Thread(target=_load_model_sync, args=(DEFAULT_MODEL_ID,), daemon=True).start()


@app.get("/")
def root():
    return {
        "message": "Qwen3-TTS Audiobook API is running. Open https://oneoverside.github.io/deutsch-cards/tts",
        **health(),
    }


@app.get("/health")
def health():
    device, _, gpu_name = _detect_device()
    return {
        "status": "ok" if _model is not None else ("loading" if _loading else "error"),
        "loaded": _model is not None,
        "loading": _loading,
        "error": _load_error,
        "model": _loaded_model_id or DEFAULT_MODEL_ID,
        "availableModels": AVAILABLE_MODELS,
        "device": device,
        "gpu": gpu_name,
        "ffmpeg": bool(FFMPEG_PATH),
        "speakers": _speakers,
        "languages": _languages,
    }


@app.post("/load-model")
def load_model(req: SwitchModelRequest):
    if req.model not in AVAILABLE_MODELS:
        raise HTTPException(status_code=400, detail=f"Unsupported model: {req.model}")
    if _loaded_model_id == req.model and _model is not None:
        return health()
    if _loading:
        return health()
    threading.Thread(target=_load_model_sync, args=(req.model,), daemon=True).start()
    return health()


@app.post("/synthesize")
def synthesize(req: SynthesizeRequest):
    target_model = req.model or _loaded_model_id or DEFAULT_MODEL_ID
    if _model is None or _loaded_model_id != target_model:
        try:
            _load_model_sync(target_model)
        except Exception as e:
            raise HTTPException(status_code=500, detail=f"Model load failed: {e}")

    text = req.text.strip()
    if not text:
        raise HTTPException(status_code=400, detail="Text is empty")

    speaker = _resolve_speaker(req.speaker)
    instruct = (req.instruct or "").strip()
    cache_key = (_loaded_model_id, text, speaker, req.language, instruct, req.normalize)

    cached = _cache.get(cache_key)
    if cached is not None:
        _cache.move_to_end(cache_key)
        return Response(content=cached, media_type="audio/wav")

    try:
        audio, sr = _synthesize_wav_array(text, speaker, req.language, instruct, req.normalize)
        wav_bytes = _encode_wav(audio, sr)
    except Exception as e:
        raise HTTPException(status_code=500, detail=f"Synthesis failed: {e}")

    _cache[cache_key] = wav_bytes
    if len(_cache) > MAX_CACHE_ITEMS:
        _cache.popitem(last=False)

    return Response(content=wav_bytes, media_type="audio/wav")


# ---------- Библиотека многоголосых аудиокниг (MP3-блоки + таймкоды) ----------

@app.post("/audiobooks/generate")
def generate_audiobook(req: GenerateAudiobookRequest):
    valid = [s for s in req.segments if s.text and s.text.strip()]
    if not valid:
        raise HTTPException(status_code=400, detail="No text segments to synthesize")

    job_id = uuid.uuid4().hex[:12]
    book_id = datetime.now().strftime("%Y%m%d_%H%M%S") + "_" + uuid.uuid4().hex[:4]

    with _jobs_lock:
        _jobs[job_id] = {
            "jobId": job_id,
            "bookId": book_id,
            "title": req.title.strip() or "Немецкая аудиокнига",
            "status": "running",
            "cancelled": False,
            "doneSegments": 0,
            "totalSegments": len(valid),
            "currentPart": 1,
            "partsReady": 0,
            "elapsedSec": 0.0,
            "etaSec": 0.0,
            "error": None,
        }

    threading.Thread(target=_run_audiobook_job, args=(job_id, book_id, req), daemon=True).start()
    return _jobs[job_id]


@app.get("/audiobooks/jobs/{job_id}")
def get_audiobook_job(job_id: str):
    with _jobs_lock:
        job = _jobs.get(job_id)
        if not job:
            raise HTTPException(status_code=404, detail="Job not found")
        return dict(job)


@app.post("/audiobooks/jobs/{job_id}/cancel")
def cancel_audiobook_job(job_id: str):
    with _jobs_lock:
        job = _jobs.get(job_id)
        if not job:
            raise HTTPException(status_code=404, detail="Job not found")
        job["cancelled"] = True
        return dict(job)


@app.get("/audiobooks")
def list_audiobooks():
    books = []
    for entry in sorted(LIBRARY_DIR.iterdir(), reverse=True):
        meta_file = entry / "book.json"
        if not entry.is_dir() or not meta_file.exists():
            continue
        try:
            data = json.loads(meta_file.read_text(encoding="utf-8"))
            parts_summary = [
                {
                    "index": p.get("index"),
                    "filename": p.get("filename"),
                    "durationSec": p.get("durationSec", 0),
                    "segmentCount": p.get("segmentCount", len(p.get("segments", []))),
                }
                for p in data.get("parts", [])
            ]
            books.append({
                "id": data.get("id", entry.name),
                "title": data.get("title", entry.name),
                "createdAt": data.get("createdAt", ""),
                "status": data.get("status", "ready"),
                "model": data.get("model", ""),
                "totalDurationSec": round(sum(p["durationSec"] for p in parts_summary), 2),
                "partCount": len(parts_summary),
                "parts": parts_summary,
            })
        except Exception:
            continue
    return books


@app.get("/audiobooks/{book_id}")
def get_audiobook(book_id: str):
    d = _safe_book_dir(book_id)
    return json.loads((d / "book.json").read_text(encoding="utf-8"))


@app.get("/audiobooks/{book_id}/parts/{filename}")
def get_audiobook_part(book_id: str, filename: str, download: int = Query(0)):
    if not re.fullmatch(r"part_\d+\.(mp3|wav)", filename):
        raise HTTPException(status_code=400, detail="Invalid filename")
    d = _safe_book_dir(book_id)
    path = d / filename
    if not path.exists():
        raise HTTPException(status_code=404, detail="Part not found")

    media_type = "audio/mpeg" if filename.endswith(".mp3") else "audio/wav"
    headers = {}
    if download:
        meta = json.loads((d / "book.json").read_text(encoding="utf-8"))
        safe_title = re.sub(r"[^\w\-]+", "_", meta.get("title", book_id)).strip("_") or book_id
        dl_name = f"{safe_title}_{filename}"
        headers["Content-Disposition"] = f'attachment; filename="{dl_name}"'
    return FileResponse(path, media_type=media_type, headers=headers)


@app.delete("/audiobooks/{book_id}")
def delete_audiobook(book_id: str):
    d = _safe_book_dir(book_id)
    shutil.rmtree(d, ignore_errors=True)
    return {"deleted": book_id}


if __name__ == "__main__":
    import uvicorn

    print(f"[Qwen3-TTS] Starting audiobook server on http://{HOST}:{PORT} (ffmpeg: {bool(FFMPEG_PATH)})", flush=True)
    uvicorn.run(app, host=HOST, port=PORT, log_level="info")
