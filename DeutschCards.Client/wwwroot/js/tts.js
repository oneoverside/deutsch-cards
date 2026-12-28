// Движок озвучки для страницы «Аудирование (TTS)»:
// 1. Локальный Qwen3-TTS сервер (http://127.0.0.1:8765) с кэшем фраз, предзагрузкой и экспортом в WAV.
// 2. Бесплатный браузерный TTS (Web Speech API) как запасной/онлайн вариант.
(function () {
    var synth = window.speechSynthesis;
    var playToken = 0;
    var currentUtterance = null;
    var currentAudio = null;
    var activeAbort = null;
    var pauseTimer = null;
    var dotNetListener = null;
    var exportAbort = null;

    // Кэш WAV-блобов для Qwen3-TTS: key -> { blob, url }
    var audioCache = new Map();
    var inflightMap = new Map();
    var MAX_CACHE = 250;

    function scoreVoice(v) {
        var name = (v.name || '').toLowerCase();
        var lang = (v.lang || '').toLowerCase();
        var score = 0;
        if (lang === 'de-de') score += 40;
        else if (lang.startsWith('de')) score += 20;
        if (name.includes('natural')) score += 100;
        if (name.includes('neural')) score += 90;
        if (name.includes('online')) score += 60;
        if (name.includes('google')) score += 50;
        if (name.includes('conrad') || name.includes('katja') || name.includes('florian') || name.includes('seraphina') || name.includes('amala')) score += 25;
        if (v.localService === false) score += 10;
        return score;
    }

    function listGermanVoices() {
        if (!synth) return [];
        var all = synth.getVoices() || [];
        var de = all.filter(function (v) {
            return (v.lang || '').toLowerCase().startsWith('de');
        });
        de.sort(function (a, b) {
            var diff = scoreVoice(b) - scoreVoice(a);
            if (diff !== 0) return diff;
            return (a.name || '').localeCompare(b.name || '');
        });
        return de.map(function (v) {
            return {
                uri: v.voiceURI || v.name,
                name: v.name,
                lang: v.lang,
                isLocal: !!v.localService,
                isNatural: /natural|neural|online/i.test(v.name || '')
            };
        });
    }

    function findVoice(uri) {
        if (!synth) return null;
        var all = synth.getVoices() || [];
        if (uri) {
            var exact = all.find(function (v) { return (v.voiceURI || v.name) === uri; });
            if (exact) return exact;
        }
        var de = listGermanVoices();
        if (de.length > 0) {
            var bestUri = de[0].uri;
            return all.find(function (v) { return (v.voiceURI || v.name) === bestUri; }) || null;
        }
        return null;
    }

    function clearPending() {
        if (pauseTimer !== null) {
            clearTimeout(pauseTimer);
            pauseTimer = null;
        }
    }

    function stopCurrentAudio() {
        if (activeAbort) {
            try { activeAbort.abort(); } catch (e) { /* ignore */ }
            activeAbort = null;
        }
        if (currentAudio) {
            try {
                currentAudio.onended = null;
                currentAudio.onerror = null;
                currentAudio.pause();
                currentAudio.currentTime = 0;
            } catch (e) { /* ignore */ }
            currentAudio = null;
        }
    }

    function notifyVoicesChanged() {
        if (!dotNetListener) return;
        try {
            dotNetListener.invokeMethodAsync('OnVoicesUpdated', listGermanVoices());
        } catch (e) { /* ignore */ }
    }

    if (synth && typeof synth.addEventListener === 'function') {
        synth.addEventListener('voiceschanged', notifyVoicesChanged);
    } else if (synth) {
        synth.onvoiceschanged = notifyVoicesChanged;
    }

    function trimUrl(baseUrl) {
        return String(baseUrl || 'http://127.0.0.1:8765').replace(/\/+$/, '');
    }

    function cacheKey(baseUrl, model, speaker, instruct, text) {
        return [trimUrl(baseUrl), model || '', speaker || '', instruct || '', text || ''].join('\u0001');
    }

    function putCache(key, blob) {
        if (audioCache.has(key)) {
            var old = audioCache.get(key);
            audioCache.delete(key);
            audioCache.set(key, old);
            return old;
        }
        var entry = { blob: blob, url: URL.createObjectURL(blob) };
        audioCache.set(key, entry);
        if (audioCache.size > MAX_CACHE) {
            var firstKey = audioCache.keys().next().value;
            var firstVal = audioCache.get(firstKey);
            audioCache.delete(firstKey);
            if (firstVal && firstVal.url) {
                try { URL.revokeObjectURL(firstVal.url); } catch (e) { /* ignore */ }
            }
        }
        return entry;
    }

    function fetchLocalWav(baseUrl, text, speaker, instruct, model, signal) {
        var key = cacheKey(baseUrl, model, speaker, instruct, text);
        if (audioCache.has(key)) {
            return Promise.resolve(audioCache.get(key));
        }
        if (inflightMap.has(key)) {
            return inflightMap.get(key);
        }

        var url = trimUrl(baseUrl) + '/synthesize';
        var body = JSON.stringify({
            text: text,
            speaker: speaker || null,
            language: 'German',
            instruct: instruct || '',
            normalize: true,
            model: model || null
        });

        var p = fetch(url, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json' },
            body: body,
            signal: signal
        }).then(function (resp) {
            if (!resp.ok) {
                return resp.text().then(function (t) {
                    throw new Error('HTTP ' + resp.status + (t ? ': ' + t.slice(0, 160) : ''));
                });
            }
            return resp.blob();
        }).then(function (blob) {
            inflightMap.delete(key);
            return putCache(key, blob);
        }).catch(function (err) {
            inflightMap.delete(key);
            throw err;
        });

        inflightMap.set(key, p);
        return p;
    }

    // Разбор простого PCM WAV (16-bit) для склейки предложений в одну главу
    function parsePcmWav(arrayBuffer) {
        var view = new DataView(arrayBuffer);
        if (view.byteLength < 44) throw new Error('Invalid WAV');
        var numChannels = view.getUint16(22, true);
        var sampleRate = view.getUint32(24, true);
        var bitsPerSample = view.getUint16(34, true);

        // Ищем chunk "data" (на случай расширенных заголовков)
        var offset = 12;
        var dataOffset = 44;
        var dataSize = view.byteLength - 44;
        while (offset + 8 <= view.byteLength) {
            var id = String.fromCharCode(
                view.getUint8(offset), view.getUint8(offset + 1),
                view.getUint8(offset + 2), view.getUint8(offset + 3)
            );
            var size = view.getUint32(offset + 4, true);
            if (id === 'data') {
                dataOffset = offset + 8;
                dataSize = Math.min(size, view.byteLength - dataOffset);
                break;
            }
            offset += 8 + size + (size % 2);
        }
        return {
            numChannels: numChannels,
            sampleRate: sampleRate,
            bitsPerSample: bitsPerSample,
            pcm: new Uint8Array(arrayBuffer, dataOffset, dataSize)
        };
    }

    function buildWavFromPcmParts(parts, sampleRate, numChannels, bitsPerSample) {
        var totalBytes = 0;
        for (var i = 0; i < parts.length; i++) totalBytes += parts[i].byteLength;

        var buf = new ArrayBuffer(44 + totalBytes);
        var view = new DataView(buf);
        function writeStr(pos, s) {
            for (var j = 0; j < s.length; j++) view.setUint8(pos + j, s.charCodeAt(j));
        }

        writeStr(0, 'RIFF');
        view.setUint32(4, 36 + totalBytes, true);
        writeStr(8, 'WAVE');
        writeStr(12, 'fmt ');
        view.setUint32(16, 16, true);
        view.setUint16(20, 1, true); // PCM
        view.setUint16(22, numChannels, true);
        view.setUint32(24, sampleRate, true);
        var byteRate = sampleRate * numChannels * (bitsPerSample / 8);
        view.setUint32(28, byteRate, true);
        view.setUint16(32, numChannels * (bitsPerSample / 8), true);
        view.setUint16(34, bitsPerSample, true);
        writeStr(36, 'data');
        view.setUint32(40, totalBytes, true);

        var out = new Uint8Array(buf, 44);
        var cursor = 0;
        for (var k = 0; k < parts.length; k++) {
            out.set(parts[k], cursor);
            cursor += parts[k].byteLength;
        }
        return new Blob([buf], { type: 'audio/wav' });
    }

    window.deutschTts = {
        isSupported: function () {
            return !!(window.speechSynthesis && window.SpeechSynthesisUtterance);
        },

        register: function (dotNetRef) {
            dotNetListener = dotNetRef;
            var voices = listGermanVoices();
            if (voices.length === 0) {
                setTimeout(notifyVoicesChanged, 250);
                setTimeout(notifyVoicesChanged, 1000);
            }
            return voices;
        },

        unregister: function () {
            dotNetListener = null;
            this.cancelExport();
            this.stop();
        },

        getVoices: function () {
            return listGermanVoices();
        },

        // --- Браузерный Web Speech API ---
        speakSentence: function (dotNetRef, index, text, voiceUri, rate, gapMs) {
            if (!synth || !window.SpeechSynthesisUtterance) {
                return false;
            }
            clearPending();
            stopCurrentAudio();
            playToken++;
            var token = playToken;
            try { synth.cancel(); } catch (e) { /* ignore */ }

            var utter = new SpeechSynthesisUtterance(text);
            utter.lang = 'de-DE';
            utter.rate = Math.max(0.5, Math.min(2.0, Number(rate) || 1.0));
            var v = findVoice(voiceUri);
            if (v) {
                utter.voice = v;
                utter.lang = v.lang || 'de-DE';
            }

            currentUtterance = utter;

            utter.onend = function () {
                if (token !== playToken) return;
                currentUtterance = null;
                var delay = Math.max(0, Number(gapMs) || 0);
                if (delay > 0) {
                    pauseTimer = setTimeout(function () {
                        if (token !== playToken) return;
                        pauseTimer = null;
                        try { dotNetRef.invokeMethodAsync('OnSentenceFinished', index); } catch (e) { /* ignore */ }
                    }, delay);
                } else {
                    try { dotNetRef.invokeMethodAsync('OnSentenceFinished', index); } catch (e) { /* ignore */ }
                }
            };

            utter.onerror = function (ev) {
                if (token !== playToken) return;
                var err = ev && ev.error ? String(ev.error) : 'error';
                if (err === 'canceled' || err === 'interrupted') return;
                currentUtterance = null;
                try { dotNetRef.invokeMethodAsync('OnSpeechError', err); } catch (e) { /* ignore */ }
            };

            try {
                synth.speak(utter);
                return true;
            } catch (e) {
                return false;
            }
        },

        // --- Локальный Qwen3-TTS сервер ---
        checkLocalServer: function (baseUrl) {
            var url = trimUrl(baseUrl) + '/health';
            return fetch(url, { method: 'GET' })
                .then(function (r) {
                    if (!r.ok) throw new Error('HTTP ' + r.status);
                    return r.json();
                })
                .catch(function (err) {
                    return {
                        status: 'offline',
                        loaded: false,
                        loading: false,
                        error: String(err && err.message ? err.message : err),
                        model: '',
                        availableModels: [],
                        device: '',
                        gpu: '',
                        speakers: [],
                        languages: []
                    };
                });
        },

        switchLocalModel: function (baseUrl, modelId) {
            var url = trimUrl(baseUrl) + '/load-model';
            return fetch(url, {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ model: modelId })
            }).then(function (r) { return r.json(); });
        },

        prefetchLocal: function (baseUrl, text, speaker, instruct, model) {
            if (!text || !String(text).trim()) return;
            fetchLocalWav(baseUrl, text, speaker, instruct, model).catch(function () { /* ignore prefetch errors */ });
        },

        speakLocalSentence: function (dotNetRef, index, baseUrl, text, speaker, instruct, model, rate, gapMs) {
            clearPending();
            stopCurrentAudio();
            if (synth) {
                try { synth.cancel(); } catch (e) { /* ignore */ }
            }
            playToken++;
            var token = playToken;
            var controller = new AbortController();
            activeAbort = controller;

            fetchLocalWav(baseUrl, text, speaker, instruct, model, controller.signal)
                .then(function (entry) {
                    if (token !== playToken) return;
                    activeAbort = null;
                    try { dotNetRef.invokeMethodAsync('OnLocalAudioReady', index); } catch (e) { /* ignore */ }

                    var audio = new Audio(entry.url);
                    audio.playbackRate = Math.max(0.5, Math.min(2.0, Number(rate) || 1.0));
                    currentAudio = audio;

                    audio.onended = function () {
                        if (token !== playToken) return;
                        currentAudio = null;
                        var delay = Math.max(0, Number(gapMs) || 0);
                        if (delay > 0) {
                            pauseTimer = setTimeout(function () {
                                if (token !== playToken) return;
                                pauseTimer = null;
                                try { dotNetRef.invokeMethodAsync('OnSentenceFinished', index); } catch (e) { /* ignore */ }
                            }, delay);
                        } else {
                            try { dotNetRef.invokeMethodAsync('OnSentenceFinished', index); } catch (e) { /* ignore */ }
                        }
                    };

                    audio.onerror = function () {
                        if (token !== playToken) return;
                        currentAudio = null;
                        try { dotNetRef.invokeMethodAsync('OnSpeechError', 'Ошибка воспроизведения WAV'); } catch (e) { /* ignore */ }
                    };

                    return audio.play();
                })
                .catch(function (err) {
                    if (token !== playToken) return;
                    if (err && err.name === 'AbortError') return;
                    activeAbort = null;
                    var msg = err && err.message ? err.message : String(err);
                    try { dotNetRef.invokeMethodAsync('OnSpeechError', msg); } catch (e) { /* ignore */ }
                });

            return true;
        },

        setLocalRate: function (rate) {
            if (currentAudio) {
                try { currentAudio.playbackRate = Math.max(0.5, Math.min(2.0, Number(rate) || 1.0)); } catch (e) { /* ignore */ }
            }
        },

        exportLocalChapter: async function (dotNetRef, baseUrl, sentences, speaker, instruct, model, pauseMs, filename) {
            this.cancelExport();
            var controller = new AbortController();
            exportAbort = controller;

            try {
                var total = sentences.length;
                var pcmParts = [];
                var sampleRate = 24000;
                var numChannels = 1;
                var bitsPerSample = 16;

                for (var i = 0; i < total; i++) {
                    if (controller.signal.aborted) return false;
                    try { await dotNetRef.invokeMethodAsync('OnExportProgress', i, total); } catch (e) { /* ignore */ }

                    var entry = await fetchLocalWav(baseUrl, sentences[i], speaker, instruct, model, controller.signal);
                    var ab = await entry.blob.arrayBuffer();
                    var parsed = parsePcmWav(ab);
                    sampleRate = parsed.sampleRate;
                    numChannels = parsed.numChannels;
                    bitsPerSample = parsed.bitsPerSample;
                    pcmParts.push(parsed.pcm);

                    if (pauseMs > 0 && i + 1 < total) {
                        var silenceBytes = Math.floor(sampleRate * (pauseMs / 1000) * numChannels * (bitsPerSample / 8));
                        if (silenceBytes > 0) {
                            pcmParts.push(new Uint8Array(silenceBytes));
                        }
                    }
                }

                try { await dotNetRef.invokeMethodAsync('OnExportProgress', total, total); } catch (e) { /* ignore */ }

                var wavBlob = buildWavFromPcmParts(pcmParts, sampleRate, numChannels, bitsPerSample);
                var dlUrl = URL.createObjectURL(wavBlob);
                var a = document.createElement('a');
                a.href = dlUrl;
                a.download = filename || 'audiobook_chapter.wav';
                document.body.appendChild(a);
                a.click();
                document.body.removeChild(a);
                setTimeout(function () { URL.revokeObjectURL(dlUrl); }, 10000);
                exportAbort = null;
                return true;
            } catch (err) {
                exportAbort = null;
                if (err && err.name === 'AbortError') return false;
                var msg = err && err.message ? err.message : String(err);
                try { await dotNetRef.invokeMethodAsync('OnExportError', msg); } catch (e) { /* ignore */ }
                return false;
            }
        },

        cancelExport: function () {
            if (exportAbort) {
                try { exportAbort.abort(); } catch (e) { /* ignore */ }
                exportAbort = null;
            }
        },

        // --- Общее управление воспроизведением ---
        pause: function () {
            clearPending();
            if (currentAudio && !currentAudio.paused) {
                try { currentAudio.pause(); } catch (e) { /* ignore */ }
                return;
            }
            if (synth && synth.speaking && !synth.paused) {
                try { synth.pause(); } catch (e) { /* ignore */ }
            }
        },

        resume: function () {
            if (currentAudio && currentAudio.paused) {
                try { currentAudio.play(); return true; } catch (e) { return false; }
            }
            if (synth && synth.paused) {
                try { synth.resume(); return true; } catch (e) { return false; }
            }
            return false;
        },

        stop: function () {
            playToken++;
            clearPending();
            stopCurrentAudio();
            currentUtterance = null;
            if (synth) {
                try { synth.cancel(); } catch (e) { /* ignore */ }
            }
        }
    };
})();
