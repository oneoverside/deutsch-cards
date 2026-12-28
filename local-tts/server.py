import io
import os
import re
import threading
import time
from collections import OrderedDict
from typing import Optional

import numpy as np
import soundfile as sf
import torch
from fastapi import FastAPI, HTTPException, Response
from fastapi.middleware.cors import CORSMiddleware
from pydantic import BaseModel

DEFAULT_MODEL_ID = os.environ.get("QWEN_TTS_MODEL", "Qwen/Qwen3-TTS-12Hz-1.7B-CustomVoice")
HOST = os.environ.get("QWEN_TTS_HOST", "127.0.0.1")
PORT = int(os.environ.get("QWEN_TTS_PORT", "8765"))
MAX_CACHE_ITEMS = 200

AVAILABLE_MODELS = [
    "Qwen/Qwen3-TTS-12Hz-1.7B-CustomVoice",
    "Qwen/Qwen3-TTS-12Hz-0.6B-CustomVoice",
]

app = FastAPI(title="Local Qwen3-TTS Server (German)")

app.add_middleware(
    CORSMiddleware,
    allow_origins=["*"],
    allow_credentials=False,
    allow_methods=["*"],
    allow_headers=["*"],
)


@app.middleware("http")
async def add_private_network_header(request, call_next):
    # Разрешает браузеру (Chrome/Edge) обращаться к http://127.0.0.1:8765
    # напрямую даже со страницы GitHub Pages (https://...).
    if request.method == "OPTIONS":
        resp = Response(status_code=204)
    else:
        resp = await call_next(request)
    resp.headers["Access-Control-Allow-Origin"] = "*"
    resp.headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS"
    resp.headers["Access-Control-Allow-Headers"] = "*"
    resp.headers["Access-Control-Allow-Private-Network"] = "true"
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


def _detect_device() -> tuple[str, torch.dtype, str]:
    if torch.cuda.is_available():
        gpu_name = torch.cuda.get_device_name(0)
        # RTX 3060 Ti (Ampere) поддерживает bfloat16 нативно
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
                del _model
                _model = None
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
                # Fallback без attn_implementation, если конкретная версия не принимает sdpa
                kwargs.pop("attn_implementation", None)
                loaded = Qwen3TTSModel.from_pretrained(model_id, **kwargs)

            _model = loaded
            _loaded_model_id = model_id
            _cache.clear()

            try:
                _speakers = list(loaded.get_supported_speakers() or [])
            except Exception:
                _speakers = ["Ryan", "Serena", "Aiden", "Vivian", "Uncle_Fu", "Dylan", "Eric", "Ono_Anna", "Sohee"]
            try:
                _languages = list(loaded.get_supported_languages() or [])
            except Exception:
                _languages = ["German", "English", "Russian"]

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
        for preferred in ("Ryan", "Serena", "Aiden"):
            for sp in _speakers:
                if sp.lower() == preferred.lower():
                    return sp
        return _speakers[0]
    return "Ryan"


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
            # На случай если 0.6B или конкретная версия не принимает instruct
            kwargs.pop("instruct", None)
            wavs, sr = _model.generate_custom_voice(**kwargs)

    audio = np.asarray(wavs[0], dtype=np.float32)
    return audio, int(sr)


def _encode_wav(audio: np.ndarray, sr: int) -> bytes:
    buf = io.BytesIO()
    sf.write(buf, audio, sr, format="WAV", subtype="PCM_16")
    return buf.getvalue()


class SynthesizeRequest(BaseModel):
    text: str
    speaker: Optional[str] = None
    language: str = "German"
    instruct: str = ""
    normalize: bool = True
    model: Optional[str] = None


class ChapterRequest(BaseModel):
    sentences: list[str]
    speaker: Optional[str] = None
    language: str = "German"
    instruct: str = ""
    pause_ms: int = 450
    normalize: bool = True
    model: Optional[str] = None


class SwitchModelRequest(BaseModel):
    model: str


@app.on_event("startup")
def _startup_preload():
    # Загружаем модель в фоне, чтобы /health сразу отвечал и UI видел статус загрузки
    threading.Thread(target=_load_model_sync, args=(DEFAULT_MODEL_ID,), daemon=True).start()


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


@app.post("/synthesize-chapter")
def synthesize_chapter(req: ChapterRequest):
    target_model = req.model or _loaded_model_id or DEFAULT_MODEL_ID
    if _model is None or _loaded_model_id != target_model:
        try:
            _load_model_sync(target_model)
        except Exception as e:
            raise HTTPException(status_code=500, detail=f"Model load failed: {e}")

    sentences = [s.strip() for s in req.sentences if s and s.strip()]
    if not sentences:
        raise HTTPException(status_code=400, detail="No sentences provided")

    speaker = _resolve_speaker(req.speaker)
    instruct = (req.instruct or "").strip()
    pause_ms = max(0, min(5000, req.pause_ms))

    chunks: list[np.ndarray] = []
    sample_rate = 24000
    for idx, sent in enumerate(sentences):
        audio, sr = _synthesize_wav_array(sent, speaker, req.language, instruct, req.normalize)
        sample_rate = sr
        chunks.append(audio)
        if pause_ms > 0 and idx + 1 < len(sentences):
            silence = np.zeros(int(sample_rate * pause_ms / 1000.0), dtype=np.float32)
            chunks.append(silence)

    full_audio = np.concatenate(chunks) if len(chunks) > 1 else chunks[0]
    wav_bytes = _encode_wav(full_audio, sample_rate)
    return Response(
        content=wav_bytes,
        media_type="audio/wav",
        headers={"Content-Disposition": 'attachment; filename="chapter.wav"'},
    )


if __name__ == "__main__":
    import uvicorn

    print(f"[Qwen3-TTS] Starting server on http://{HOST}:{PORT}", flush=True)
    uvicorn.run(app, host=HOST, port=PORT, log_level="info")
