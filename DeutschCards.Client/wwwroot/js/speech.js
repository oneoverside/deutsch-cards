// Диктовка через встроенный Web Speech API (Chrome/Edge).
// Без сервера: распознавание выполняет сам браузер.
(function () {
    var rec = null;
    var listeningKey = null;

    function ctor() {
        var SR = window.SpeechRecognition || window.webkitSpeechRecognition;
        return SR ? new SR() : null;
    }

    window.telcSpeech = {
        isSupported: function () {
            return !!(window.SpeechRecognition || window.webkitSpeechRecognition);
        },
        isListening: function () {
            return listeningKey !== null;
        },
        toggle: function (dotNetRef, key, lang) {
            if (listeningKey !== null) {
                try { rec.stop(); } catch (e) { /* ignore */ }
                return Promise.resolve('stopping');
            }
            var r = ctor();
            if (!r) return Promise.resolve('unsupported');
            rec = r;
            listeningKey = key;
            r.lang = lang || 'de-DE';
            r.interimResults = true;
            r.continuous = false;
            r.maxAlternatives = 1;
            r.onresult = function (ev) {
                var fin = '', inter = '';
                for (var i = ev.resultIndex; i < ev.results.length; i++) {
                    var txt = ev.results[i][0].transcript;
                    if (ev.results[i].isFinal) fin += txt;
                    else inter += txt;
                }
                dotNetRef.invokeMethodAsync('OnSpeechResult', key, fin, inter);
            };
            r.onerror = function (ev) {
                var err = (ev && ev.error) ? ev.error : 'unknown';
                dotNetRef.invokeMethodAsync('OnSpeechError', key, String(err));
            };
            r.onend = function () {
                listeningKey = null;
                dotNetRef.invokeMethodAsync('OnSpeechEnd', key);
            };
            try {
                r.start();
                return Promise.resolve('started');
            } catch (e) {
                listeningKey = null;
                return Promise.resolve('error:' + e);
            }
        },
        stop: function () {
            if (rec && listeningKey !== null) {
                try { rec.stop(); } catch (e) { /* ignore */ }
            }
            return Promise.resolve('ok');
        }
    };
})();
