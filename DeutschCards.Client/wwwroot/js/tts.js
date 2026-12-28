// Бесплатный браузерный TTS (Web Speech API) с пофразным чтением,
// выбором немецких голосов (приоритет Microsoft Natural / Neural / Google)
// и защитой от обрыва длинных фраз в Chrome.
(function () {
    var synth = window.speechSynthesis;
    var playToken = 0;
    var currentUtterance = null;
    var pauseTimer = null;
    var dotNetListener = null;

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

    window.deutschTts = {
        isSupported: function () {
            return !!(window.speechSynthesis && window.SpeechSynthesisUtterance);
        },

        register: function (dotNetRef) {
            dotNetListener = dotNetRef;
            // Некоторые браузеры подгружают голоса асинхронно после первого вызова getVoices().
            var voices = listGermanVoices();
            if (voices.length === 0) {
                setTimeout(notifyVoicesChanged, 250);
                setTimeout(notifyVoicesChanged, 1000);
            }
            return voices;
        },

        unregister: function () {
            dotNetListener = null;
            this.stop();
        },

        getVoices: function () {
            return listGermanVoices();
        },

        speakSentence: function (dotNetRef, index, text, voiceUri, rate, gapMs) {
            if (!synth || !window.SpeechSynthesisUtterance) {
                return false;
            }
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
