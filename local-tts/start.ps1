param(
    [string]$Model = "Qwen/Qwen3-TTS-12Hz-1.7B-CustomVoice",
    [int]$Port = 8765
)

$ErrorActionPreference = "Stop"
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
$venvDir = Join-Path $dir ".venv"
$venvPy = Join-Path $venvDir "Scripts\python.exe"

if (-not (Test-Path $venvPy)) {
    Write-Host "Creating Python 3.12 virtual environment in $venvDir..." -ForegroundColor Cyan
    if (Get-Command uv -ErrorAction SilentlyContinue) {
        & uv venv $venvDir --python 3.12
    } else {
        & py -3.12 -m venv $venvDir
    }
    if ($LASTEXITCODE -ne 0) { throw "Failed to create venv." }

    Write-Host "Installing PyTorch (CUDA 12.6) + qwen-tts + FastAPI..." -ForegroundColor Cyan
    if (Get-Command uv -ErrorAction SilentlyContinue) {
        & uv pip install --python $venvPy torch torchaudio --index-url https://download.pytorch.org/whl/cu126
        & uv pip install --python $venvPy qwen-tts fastapi uvicorn soundfile numpy
    } else {
        & $venvPy -m pip install --upgrade pip
        & $venvPy -m pip install torch torchaudio --index-url https://download.pytorch.org/whl/cu126
        & $venvPy -m pip install qwen-tts fastapi uvicorn soundfile numpy
    }
    if ($LASTEXITCODE -ne 0) { throw "Failed to install packages." }
}

$env:QWEN_TTS_MODEL = $Model
$env:QWEN_TTS_PORT = "$Port"
Write-Host "Starting local Qwen3-TTS server on http://127.0.0.1:$Port (model: $Model)..." -ForegroundColor Green
& $venvPy (Join-Path $dir "server.py")
