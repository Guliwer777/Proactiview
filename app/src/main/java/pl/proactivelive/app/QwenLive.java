package pl.proactivelive.app;

import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.util.Base64;

import java.util.List;
import java.io.ByteArrayOutputStream;
import java.util.function.Consumer;
import java.util.concurrent.TimeUnit;
import java.util.regex.Pattern;

import okhttp3.OkHttpClient;
import okhttp3.Request;
import okhttp3.Response;
import okhttp3.WebSocket;
import okhttp3.WebSocketListener;
import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

final class QwenLive extends LiveSession {
    static final String NAME = "Qwen Omni (Alibaba)";
    private static final Pattern WORKSPACE = Pattern.compile("[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?");
    private static final OkHttpClient HTTP = new OkHttpClient.Builder().followRedirects(false)
            .connectTimeout(15, TimeUnit.SECONDS).pingInterval(20, TimeUnit.SECONDS).build();
    private final Handler main = new Handler(Looper.getMainLooper());
    private final GeminiLive.Listener listener;
    private final ActiveCall.Model model;
    private final String instructions;
    private Consumer<byte[]> sampleFinished;
    private final ByteArrayOutputStream sampleAudio = new ByteArrayOutputStream();
    private final Runnable timeout = () -> fail(R.string.call_timeout);
    private WebSocket socket;
    private boolean ready;
    private boolean hasAudio;
    private boolean pendingText;
    private boolean restorePrompt;
    private int microphone;
    private int camera;
    private long lastFrame;

    static boolean validWorkspace(String id) { return WORKSPACE.matcher(id).matches(); }

    QwenLive(ActiveCall.Model model, List<HistoryStore.Entry> history, GeminiLive.Listener listener) {
        this.model = model;
        this.listener = listener;
        StringBuilder context = new StringBuilder(model.instruction());
        if (!history.isEmpty()) context.append("\nPrevious conversation for context only:");
        for (int i = Math.max(0, history.size() - 12); i < history.size(); i++) {
            var entry = history.get(i);
            context.append(entry.gemini() ? "\nAssistant: " : "\nUser: ").append(entry.text());
        }
        instructions = context.toString();
    }

    static QwenLive sample(String voice, String workspace, String text, Consumer<byte[]> finished) {
        String prompt = "Read the following sentence exactly once in its original language. Do not translate it or add any words: " + text;
        QwenLive session = new QwenLive(new ActiveCall.Model("qwen", "", voice, false, prompt, workspace), List.of(), null);
        session.sampleFinished = finished;
        return session;
    }

    @Override synchronized void start(String key) {
        if (!validWorkspace(model.workspace())) {
            if (sampleFinished != null) sampleFinished.accept(null);
            else listener.onEnded(R.string.call_api_error);
            return;
        }
        String endpoint = "wss://" + model.workspace()
                + ".ap-southeast-1.maas.aliyuncs.com/api-ws/v1/realtime?model=qwen3.8-omni-flash-realtime";
        Request request = new Request.Builder().url(endpoint).header("Authorization", "Bearer " + key).build();
        main.postDelayed(timeout, 30000);
        socket = HTTP.newWebSocket(request, new WebSocketListener() {
            @Override public void onMessage(WebSocket ws, String text) {
                main.post(() -> {
                    if (socket != ws) return;
                    try { handle(new JSONObject(text)); }
                    catch (JSONException | IllegalArgumentException e) { fail(R.string.call_api_error); }
                });
            }

            @Override public void onFailure(WebSocket ws, Throwable error, Response response) {
                int code = response == null ? 0 : response.code();
                main.post(() -> fail(code == 429 || code == 402 ? R.string.call_quota_error
                        : code >= 400 && code < 500 ? R.string.call_api_error : R.string.call_network_error));
            }

            @Override public void onClosing(WebSocket ws, int code, String reason) {
                main.post(() -> fail(R.string.call_closed));
            }
        });
    }

    private synchronized void handle(JSONObject event) throws JSONException {
        String type = event.getString("type");
        if (sampleFinished != null && ready && !type.equals("error")) {
            if (type.equals("response.audio.delta")) {
                byte[] bytes = Base64.decode(event.getString("delta"), Base64.DEFAULT);
                sampleAudio.write(bytes, 0, bytes.length);
            } else if (type.equals("response.done")) {
                close();
                sampleFinished.accept(sampleAudio.size() > 0 ? OpenAiVoiceSample.wave(sampleAudio.toByteArray()) : null);
            }
            return;
        }
        switch (type) {
            case "session.created" -> send("session.update", "session", new JSONObject()
                    .put("modalities", new JSONArray(List.of("text", "audio")))
                    .put("instructions", instructions).put("enable_search", model.webSearch())
                    .put("input_audio_transcription", new JSONObject().put("model", "qwen3-asr-flash-realtime"))
                    .put("turn_detection", new JSONObject().put("type", "semantic_vad"))
                    .put("audio", new JSONObject()
                            .put("input", new JSONObject().put("format", format(16000)))
                            .put("output", new JSONObject().put("voice", model.voice()).put("format", format(24000)))));
            case "session.updated" -> {
                if (!ready) {
                    ready = true;
                    main.removeCallbacks(timeout);
                    if (sampleFinished != null) {
                        main.postDelayed(timeout, 20000);
                        send("response.create", null, null);
                    } else listener.onConnected();
                } else if (pendingText) {
                    pendingText = false;
                    restorePrompt = true;
                    send("response.create", null, null);
                }
            }
            case "input_audio_buffer.speech_started" -> listener.onInterrupted();
            case "conversation.item.input_audio_transcription.completed" -> listener.onTranscript(false, event.optString("transcript"));
            case "response.audio_transcript.delta" -> listener.onTranscript(true, event.optString("delta"));
            case "response.audio.delta" -> listener.onAudio(Base64.decode(event.getString("delta"), Base64.DEFAULT));
            case "response.done" -> {
                if (restorePrompt) {
                    restorePrompt = false;
                    send("session.update", "session", new JSONObject().put("instructions", instructions));
                }
                listener.onTurnComplete();
            }
            case "error" -> {
                String code = event.getJSONObject("error").optString("code").toLowerCase(java.util.Locale.ROOT);
                fail(code.contains("quota") || code.contains("balance") ? R.string.call_quota_error : R.string.call_api_error);
            }
        }
    }

    private JSONObject format(int rate) throws JSONException {
        return new JSONObject().put("type", "pcm").put("sample_rate", rate);
    }

    private boolean send(String type, String field, Object value) {
        if (socket == null || socket.queueSize() > 512 * 1024) return false;
        try {
            JSONObject data = new JSONObject().put("type", type);
            if (field != null) data.put(field, value);
            return socket.send(data.toString());
        } catch (JSONException e) { return false; }
    }

    @Override synchronized boolean audio(int token, byte[] pcm, int length) {
        if (!ready || token != microphone) return false;
        boolean sent = send("input_audio_buffer.append", "audio", Base64.encodeToString(pcm, 0, length, Base64.NO_WRAP));
        hasAudio |= sent;
        return sent;
    }

    @Override synchronized void video(int token, byte[] jpeg) {
        long now = SystemClock.elapsedRealtime();
        if (!ready || !hasAudio || token != camera || now - lastFrame < 1000 || jpeg.length > 190000) return;
        if (send("input_image_buffer.append", "image", Base64.encodeToString(jpeg, Base64.NO_WRAP))) lastFrame = now;
    }

    @Override synchronized boolean sendText(String text) {
        if (!ready || pendingText || restorePrompt) return false;
        try {
            pendingText = send("session.update", "session", new JSONObject().put("instructions",
                    instructions + "\nRespond once to this user message: " + text));
            return pendingText;
        } catch (JSONException e) { return false; }
    }

    @Override synchronized int replaceMicrophone() {
        hasAudio = false;
        return ++microphone;
    }
    @Override synchronized int replaceCamera() { return ++camera; }
    @Override synchronized GeminiLive.MediaTokens pauseInputs() {
        return new GeminiLive.MediaTokens(replaceMicrophone(), replaceCamera());
    }
    private synchronized void fail(int status) {
        if (socket == null) return;
        close();
        if (sampleFinished != null) sampleFinished.accept(null);
        else listener.onEnded(status);
    }
    @Override synchronized void close() {
        main.removeCallbacks(timeout);
        ready = false;
        if (socket != null) socket.cancel();
        socket = null;
    }
}
