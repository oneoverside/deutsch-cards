// Движок озвучки для страницы «Аудирование (TTS)»:
// 1. Локальный Qwen3-TTS сервер (многоголосые MP3-аудиокниги + таймкоды синхронизации текста).
// 2. Синхронный MP3-плеер с подсветкой текущей фразы и перемоткой по клику.
// 3. Бесплатный браузерный TTS (Web Speech API) как запасной вариант.
(function () {
    var synth = window.speechSynthesis;
    var playToken = 0;
    var currentUtterance = null;
    var pauseTimer = null;
    var dotNetListener = null;

    // Состояние синхронного MP3-плеера аудиокниг
    var bookAudioEl = null;
    var bookSegments = [];
    var bookLastIdx = -1;
    var bookDotNet = null;
    var bookAutoScroll = true;

    function trimUrl(baseUrl) {
        return String(baseUrl || 'http://127.0.0.1:8765').replace(/\/+$/, '');
    }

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

    function findSegmentAtTime(t) {
        if (!bookSegments || bookSegments.length === 0) return -1;
        // Бинарный поиск активной фразы (с небольшим допуском на паузы между фразами)
        var lo = 0, hi = bookSegments.length - 1, best = -1;
        while (lo <= hi) {
            var mid = (lo + hi) >> 1;
            var s = bookSegments[mid];
            if (t >= s.startSec) {
                best = mid;
                lo = mid + 1;
            } else {
                hi = mid - 1;
            }
        }
        return best;
    }

    function onBookTimeUpdate() {
        if (!bookAudioEl || !bookDotNet) return;
        var idx = findSegmentAtTime(bookAudioEl.currentTime || 0);
        if (idx !== bookLastIdx) {
            bookLastIdx = idx;
            try { bookDotNet.invokeMethodAsync('OnBookSegmentChanged', idx); } catch (e) { /* ignore */ }
            if (bookAutoScroll && idx >= 0) {
                var el = document.getElementById('book-seg-' + idx);
                if (el && typeof el.scrollIntoView === 'function') {
                    try { el.scrollIntoView({ behavior: 'smooth', block: 'nearest' }); } catch (e) { /* ignore */ }
                }
            }
        }
    }

    function onBookEnded() {
        if (!bookDotNet) return;
        try { bookDotNet.invokeMethodAsync('OnBookPartEnded'); } catch (e) { /* ignore */ }
    }

    function detachBookAudio() {
        if (bookAudioEl) {
            try {
                bookAudioEl.removeEventListener('timeupdate', onBookTimeUpdate);
                bookAudioEl.removeEventListener('seeked', onBookTimeUpdate);
                bookAudioEl.removeEventListener('ended', onBookEnded);
            } catch (e) { /* ignore */ }
            bookAudioEl = null;
        }
        bookSegments = [];
        bookLastIdx = -1;
    }

    function fetchJson(url, opts) {
        return fetch(url, opts).then(function (r) {
            if (!r.ok) {
                return r.text().then(function (t) {
                    throw new Error('HTTP ' + r.status + (t ? ': ' + t.slice(0, 180) : ''));
                });
            }
            return r.json();
        });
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
            bookDotNet = null;
            detachBookAudio();
            this.stop();
        },

        copyText: function (text) {
            if (navigator.clipboard && navigator.clipboard.writeText) {
                return navigator.clipboard.writeText(text).then(function () { return true; }).catch(function () { return false; });
            }
            return Promise.resolve(false);
        },

        // --- Локальный Qwen3-TTS API ---
        checkLocalServer: function (baseUrl) {
            return fetchJson(trimUrl(baseUrl) + '/health', { method: 'GET' })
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
                        ffmpeg: false,
                        speakers: [],
                        languages: []
                    };
                });
        },

        switchLocalModel: function (baseUrl, modelId) {
            return fetchJson(trimUrl(baseUrl) + '/load-model', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ model: modelId })
            });
        },

        startAudiobookJob: function (baseUrl, payload) {
            var ctrl = new AbortController();
            var timer = setTimeout(function () { ctrl.abort(); }, 15000);
            return fetchJson(trimUrl(baseUrl) + '/audiobooks/generate', {
                method: 'POST',
                headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify(payload),
                signal: ctrl.signal
            }).finally(function () { clearTimeout(timer); });
        },

        getAudiobookJob: function (baseUrl, jobId) {
            return fetchJson(trimUrl(baseUrl) + '/audiobooks/jobs/' + encodeURIComponent(jobId), { method: 'GET' });
        },

        cancelAudiobookJob: function (baseUrl, jobId) {
            return fetchJson(trimUrl(baseUrl) + '/audiobooks/jobs/' + encodeURIComponent(jobId) + '/cancel', { method: 'POST' });
        },

        listAudiobooks: function (baseUrl) {
            return fetchJson(trimUrl(baseUrl) + '/audiobooks', { method: 'GET' })
                .catch(function () { return []; });
        },

        getAudiobook: function (baseUrl, bookId) {
            return fetchJson(trimUrl(baseUrl) + '/audiobooks/' + encodeURIComponent(bookId), { method: 'GET' });
        },

        deleteAudiobook: function (baseUrl, bookId) {
            return fetchJson(trimUrl(baseUrl) + '/audiobooks/' + encodeURIComponent(bookId), { method: 'DELETE' });
        },

        // --- Синхронный MP3-плеер аудиокниг ---
        attachBookPlayer: function (dotNetRef, elementId, segments, rate, autoScroll, autoPlay) {
            detachBookAudio();
            bookDotNet = dotNetRef;
            bookSegments = segments || [];
            bookAutoScroll = !!autoScroll;
            bookLastIdx = -1;

            var el = document.getElementById(elementId);
            if (!el) return false;
            bookAudioEl = el;
            el.playbackRate = Math.max(0.5, Math.min(2.0, Number(rate) || 1.0));
            el.addEventListener('timeupdate', onBookTimeUpdate);
            el.addEventListener('seeked', onBookTimeUpdate);
            el.addEventListener('ended', onBookEnded);

            if (autoPlay) {
                try { el.play(); } catch (e) { /* ignore */ }
            }
            return true;
        },

        setBookPlayerOptions: function (rate, autoScroll) {
            bookAutoScroll = !!autoScroll;
            if (bookAudioEl) {
                try { bookAudioEl.playbackRate = Math.max(0.5, Math.min(2.0, Number(rate) || 1.0)); } catch (e) { /* ignore */ }
            }
        },

        seekBookPlayer: function (seconds, playNow) {
            if (!bookAudioEl) return;
            try {
                bookAudioEl.currentTime = Math.max(0, Number(seconds) || 0);
                onBookTimeUpdate();
                if (playNow) bookAudioEl.play();
            } catch (e) { /* ignore */ }
        },

        skipBookPlayer: function (deltaSeconds) {
            if (!bookAudioEl) return;
            try {
                var target = Math.max(0, (bookAudioEl.currentTime || 0) + (Number(deltaSeconds) || 0));
                if (isFinite(bookAudioEl.duration)) target = Math.min(bookAudioEl.duration, target);
                bookAudioEl.currentTime = target;
                onBookTimeUpdate();
            } catch (e) { /* ignore */ }
        },

        detachBookPlayer: function () {
            detachBookAudio();
        },

        // --- Браузерный Web Speech API (запасной режим) ---
        speakSentence: function (dotNetRef, index, text, voiceUri, rate, gapMs) {
            if (!synth || !window.SpeechSynthesisUtterance) return false;
            clearPending();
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

        pause: function () {
            clearPending();
            if (synth && synth.speaking && !synth.paused) {
                try { synth.pause(); } catch (e) { /* ignore */ }
            }
        },

        resume: function () {
            if (synth && synth.paused) {
                try { synth.resume(); } catch (e) { /* ignore */ }
                return true;
            }
            return false;
        },

        stop: function () {
            playToken++;
            clearPending();
            currentUtterance = null;
            if (synth) {
                try { synth.cancel(); } catch (e) { /* ignore */ }
            }
        }
    };
})();
