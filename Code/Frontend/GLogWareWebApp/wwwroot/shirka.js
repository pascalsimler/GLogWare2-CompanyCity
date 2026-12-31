window.shirka = (() => {
    let recognition = null;

    return {
        startListening(dotNetRef) {
            const SR = window.SpeechRecognition || window.webkitSpeechRecognition;
            if (!SR) return false;
            recognition = new SR();
            recognition.lang = 'fr-FR';
            recognition.interimResults = true;
            recognition.continuous = false;
            recognition.onresult = e => {
                const r = e.results[e.results.length - 1];
                dotNetRef.invokeMethodAsync('OnSpeechResult', r[0].transcript, r.isFinal);
            };
            recognition.onend = () => dotNetRef.invokeMethodAsync('OnSpeechEnded');
            recognition.onerror = () => dotNetRef.invokeMethodAsync('OnSpeechEnded');
            recognition.start();
            return true;
        },
        stopListening() {
            if (recognition) { recognition.stop(); recognition = null; }
        },
        speak(text) {
            if (!window.speechSynthesis) return;
            window.speechSynthesis.cancel();
            const u = new SpeechSynthesisUtterance(text);
            u.lang = 'fr-FR';
            window.speechSynthesis.speak(u);
        },
        stopSpeaking() {
            if (window.speechSynthesis) window.speechSynthesis.cancel();
        }
    };
})();
