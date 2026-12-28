package pl.proactivelive.app;

import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.util.Base64;

import java.util.List;
import java.util.concurrent.TimeUnit;

import okio.ByteString;
import okhttp3.OkHttpClient;
import okhttp3.Request;
import okhttp3.Response;
import okhttp3.WebSocket;
import okhttp3.WebSocketListener;
import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

final class DuplexLive extends LiveSession {
    static final String NAME = "Gemini Live Duplex 1";
    private static final OkHttpClient HTTP = new OkHttpClient.Builder().followRedirects(false)
            .connectTimeout(15, TimeUnit.SECONDS).pingInterval(20, TimeUnit.SECONDS).build();
    private final Handler main = new Handler(Looper.getMainLooper());
    private final GeminiLive.Listener listener;
    private final ActiveCall.Model model;
    private final String instructions;
    private final Runnable timeout = () -> fail(R.string.call_timeout);
    private WebSocket socket;
    private String apiKey;
    private String errorCode = "";

    String errorCode() { return errorCode; }
    private String interactionId;
    private record Caption(boolean model, StringBuilder text) {}
    private final java.util.Map<String, Caption> transcripts = new java.util.HashMap<>();
    private boolean ready;
    private int microphone;
    private int camera;
    private long lastFrame;

    DuplexLive(ActiveCall.Model model, List<HistoryStore.Entry> history, GeminiLive.Listener listener) {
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

    @Override synchronized void start(String key) {
        apiKey = key;
        Request request = new Request.Builder()
                .url("wss://generativelanguage.googleapis.com/v1beta/interactions/live")
                .header("x-goog-api-key", key).build();
        main.postDelayed(timeout, 30000);
        socket = HTTP.newWebSocket(request, new WebSocketListener() {
            @Override public void onOpen(WebSocket ws, Response response) {
                main.post(() -> {
                    if (socket != ws) return;
                    try {
                        JSONObject request = interactionId == null ? setup()
                                : new JSONObject().put("event_type", "interaction.connect").put("id", interactionId);
                        ws.send(request.toString());
                    }
                    catch (JSONException e) { fail(R.string.call_api_error); }
                });
            }

            @Override public void onMessage(WebSocket ws, ByteString message) {
                onMessage(ws, message.utf8());
            }

            @Override public void onMessage(WebSocket ws, String text) {
                main.post(() -> {
                    if (socket != ws) return;
                    try { handle(new JSONObject(text)); }
                    catch (JSONException | IllegalArgumentException e) { fail(R.string.call_api_error); }
                });
            }

            @Override public void onFailure(WebSocket ws, Throwable error, Response response) {
                int code = response == null ? 0 : response.code();
                main.post(() -> {
                    if (socket != ws) return;
                    if (code != 0) errorCode = "HTTP " + code;
                    fail(code == 429 || code == 402 ? R.string.call_quota_error
                            : code >= 400 && code < 500 ? R.string.call_api_error : R.string.call_network_error);
                });
            }

            @Override public void onClosing(WebSocket ws, int code, String reason) {
                main.post(() -> {
                    if (socket != ws) return;
                    errorCode = "WebSocket " + code;
                    fail(GeminiLive.serviceStatus(code, reason));
                });
            }
        });
    }

    private JSONObject setup() throws JSONException {
        JSONObject config = new JSONObject().put("thinking_level", "low");
        if (!model.voice().isEmpty()) {
            config.put("speech_config", new JSONArray().put(new JSONObject().put("voice", model.voice())));
        }
        JSONObject live = GeminiLive.setup(instructions, "", null, false, false).getJSONObject("setup");
        JSONArray tools = live.getJSONArray("tools").getJSONObject(0).getJSONArray("functionDeclarations");
        for (int i = 0; i < tools.length(); i++) {
            JSONObject tool = tools.getJSONObject(i);
            tool.remove("behavior");
            tool.put("type", "function");
            if (tool.has("parameters")) {
                tool.put("parameters", new JSONObject(tool.getJSONObject("parameters").toString()
                        .replace("STRING", "string").replace("BOOLEAN", "boolean").replace("OBJECT", "object")));
            }
        }
        if (model.webSearch()) tools.put(new JSONObject().put("type", "google_search"));
        return new JSONObject().put("event_type", "interaction.create").put("store", false)
                .put("model", "gemini-live-duplex-1").put("generation_config", config).put("tools", tools)
                .put("system_instruction", live.getJSONObject("systemInstruction").getJSONArray("parts")
                        .getJSONObject(0).getString("text"));
    }

    private long lastAudio;
    private final Runnable silence = new Runnable() {
        @Override public void run() {
            synchronized (DuplexLive.this) {
                if (!ready) return;
                if (SystemClock.elapsedRealtime() - lastAudio >= 150) {
                    send("input.audio.append", "data", Base64.encodeToString(new byte[6400], Base64.NO_WRAP));
                }
                main.postDelayed(this, 200);
            }
        }
    };

    private synchronized void handle(JSONObject event) throws JSONException {
        switch (event.getString("event_type")) {
            case "interaction.created", "interaction.connected" -> {
                if (ready) return;
                interactionId = event.optString("interaction_id", interactionId);
                ready = true;
                main.removeCallbacks(timeout);
                main.post(silence);
                listener.onConnected();
            }
            case "output.transcript.start" -> transcripts.put(event.getString("transcript_id"),
                    new Caption("model".equals(event.optString("source")), new StringBuilder()));
            case "output.transcript.delta" -> {
                Caption caption = transcripts.get(event.getString("transcript_id"));
                if (caption != null && !"interim".equals(event.optString("transcription_type")))
                    caption.text().append(event.optString("text"));
            }
            case "output.transcript.stop" -> {
                Caption caption = transcripts.remove(event.getString("transcript_id"));
                if (caption != null && caption.text().length() > 0) {
                    listener.onTranscript(caption.model(), caption.text().toString());
                    listener.onTurnComplete();
                }
            }
            case "output.audio.append" -> listener.onAudio(Base64.decode(event.getString("data"), Base64.DEFAULT));
            case "function_call" -> respond(event);
            case "interaction.completed", "interaction.cancelled" -> fail(R.string.call_ended);
            case "interaction.requires_reconnection" -> {
                if (interactionId == null) { fail(R.string.call_network_error); return; }
                ready = false;
                main.removeCallbacks(silence);
                socket.send("{\"event_type\":\"interaction.disconnect\"}");
                socket.close(1000, null);
                socket = null;
                listener.onReconnecting();
                start(apiKey);
            }
            case "error" -> {
                String code = event.getJSONObject("error").optString("code").toLowerCase(java.util.Locale.ROOT);
                // Only expose known status codes, never the raw server message or request.
                errorCode = switch (code) {
                    case "invalid_argument", "permission_denied", "unauthenticated", "not_found",
                         "rate_limit_exceeded", "quota_exceeded", "resource_exhausted", "too_many_requests",
                         "unavailable", "internal", "failed_precondition" -> code;
                    default -> "";
                };
                fail(code.contains("quota") || code.contains("rate_limit") || code.contains("balance")
                        || code.equals("resource_exhausted") || code.equals("too_many_requests")
                        ? R.string.call_quota_error : R.string.call_api_error);
            }
        }
    }

    private void respond(JSONObject event) throws JSONException {
        String name = event.getString("name");
        JSONObject args = event.optJSONObject("arguments");
        if (args == null) args = new JSONObject();
        JSONObject reply = new JSONObject().put("event_type", "function_result")
                .put("name", name).put("call_id", event.getString("call_id"));
        WebSocket source = socket;
        if ("take_photo".equals(name) || "take_screenshot".equals(name)) {
            listener.onCaptureRequested("take_screenshot".equals(name), args.optString("name"),
                    args.optBoolean("userNamed"), result -> {
                        if (socket != source) return;
                        try {
                            reply.put("is_error", result.error() != null).put("result", result.error() == null
                                    ? new JSONObject().put("saved", true).put("fileName", result.fileName())
                                    : new JSONObject().put("error", result.error()));
                            source.send(reply.toString());
                        } catch (JSONException e) { fail(R.string.call_api_error); }
                    });
            return;
        }
        JSONObject result = new JSONObject();
        boolean end = "end_call".equals(name) && listener.canEndByVoice();
        if (end) result.put("ended", true);
        else if ("get_device_light".equals(name)) {
            var state = listener.lightStatus();
            result.put("enabled", state.enabled()).put("checking", state.checking()).put("canOffer", state.canOffer());
        } else if ("set_device_light".equals(name) && args.opt("enabled") instanceof Boolean enabled) {
            String error = listener.onLightRequested(enabled);
            if (error == null) result.put("enabled", enabled);
            else result.put("error", error);
        } else result.put("error", "Unavailable");
        source.send(reply.put("is_error", result.has("error")).put("result", result).toString());
        if (end) fail(R.string.call_ended);
    }

    private boolean send(String type, String field, Object value) {
        if (socket == null || socket.queueSize() > 512 * 1024) return false;
        try {
            JSONObject data = new JSONObject().put("event_type", type);
            if ("input.video.append".equals(type)) data.put("mime_type", "image/jpeg");
            if (field != null) data.put(field, value);
            return socket.send(data.toString());
        } catch (JSONException e) { return false; }
    }

    @Override synchronized boolean audio(int token, byte[] pcm, int length) {
        if (!ready || token != microphone) return false;
        boolean sent = send("input.audio.append", "data", Base64.encodeToString(pcm, 0, length, Base64.NO_WRAP));
        if (sent) lastAudio = SystemClock.elapsedRealtime();
        return sent;
    }

    @Override synchronized void video(int token, byte[] jpeg) {
        long now = SystemClock.elapsedRealtime();
        if (!ready || token != camera || now - lastFrame < 1000 || jpeg.length > 190000) return;
        if (send("input.video.append", "data", Base64.encodeToString(jpeg, Base64.NO_WRAP))) lastFrame = now;
    }

    @Override synchronized boolean sendText(String text) { return false; }

    @Override synchronized int replaceMicrophone() {
        return ++microphone;
    }
    @Override synchronized int replaceCamera() { return ++camera; }
    @Override synchronized GeminiLive.MediaTokens pauseInputs() {
        return new GeminiLive.MediaTokens(replaceMicrophone(), replaceCamera());
    }
    private synchronized void fail(int status) {
        if (socket == null) return;
        close();
        listener.onEnded(status);
    }
    @Override synchronized void close() {
        main.removeCallbacks(timeout);
        ready = false;
        main.removeCallbacks(silence);
        if (socket != null) {
            socket.send("{\"event_type\":\"interaction.complete\"}");
            socket.close(1000, null);
        }
        socket = null;
    }
}
