package pl.proactivelive.app;

import java.io.File;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.nio.file.StandardOpenOption;
import java.time.Instant;
import java.time.format.DateTimeParseException;
import java.util.ArrayDeque;
import java.util.Deque;

/** Dostęp tylko z kolejki zapisu aplikacji. Żadne zdarzenie nie przyjmuje dowolnego tekstu. */
final class DiagnosticLog {
    static final int MAX_BYTES = 1_000_000;
    static final long MAX_AGE_MS = 24 * 60 * 60 * 1000L;

    enum Event {
        APP_START, FOREGROUND, BACKGROUND,
        GEMINI_4_LIVE, GEMINI_LIVE_DUPLEX_1, GPT_LIVE_1_2,
        CONNECTED_MS, FIRST_AUDIO_AFTER_CONNECT_MS, INPUT_TRANSCRIPT_TO_AUDIO_MS, RECONNECTING, SWITCH_MODEL,
        CALL_END, INTERRUPTED, MEDIA_PAUSE, MEDIA_RESUME, PHONE_PAUSE, PHONE_RESUME,
        MIC_STREAMING, MIC_ERROR, CAMERA_READY, CAMERA_ERROR,
        BACKGROUND_ERROR, AUDIO_ERROR, API_ERROR, TIMEOUT, NETWORK_ERROR, QUOTA_ERROR, CONNECTION_LOST,
        HISTORY_ERROR, KEY_ERROR
    }

    private record Row(long time, String line) {}

    private final File file;
    private final int limit;
    private final Deque<Row> rows = new ArrayDeque<>();
    private int bytes;
    private boolean loaded;

    DiagnosticLog(File file) {
        this(file, MAX_BYTES);
    }

    DiagnosticLog(File file, int limit) {
        this.file = file;
        this.limit = limit;
    }

    private static Row row(long time, Event event, long elapsed) {
        boolean measured = event == Event.CONNECTED_MS || event == Event.FIRST_AUDIO_AFTER_CONNECT_MS
                || event == Event.INPUT_TRANSCRIPT_TO_AUDIO_MS;
        String duration = measured ? " " + Math.max(0, Math.min(MAX_AGE_MS, elapsed)) : "";
        return new Row(time, Instant.ofEpochMilli(time) + " " + event.name() + duration + "\n");
    }

    private void add(Row row) {
        rows.addLast(row);
        // Znacznik UTC, kod i liczba milisekund to wyłącznie znaki ASCII.
        bytes += row.line().length();
        while (bytes > limit) bytes -= rows.removeFirst().line().length();
    }

    private void read(long now) throws IOException {
        rows.clear();
        bytes = 0;
        if (!file.isFile()) return;
        try (var reader = Files.newBufferedReader(file.toPath(), StandardCharsets.ISO_8859_1)) {
            for (String line; (line = reader.readLine()) != null;) {
                String[] parts = line.split(" ", -1);
                if (parts.length != 2 && parts.length != 3) continue;
                try {
                    long time = Instant.parse(parts[0]).toEpochMilli();
                    if (time <= now - MAX_AGE_MS || time > now) continue;
                    Event code = Event.valueOf(parts[1]);
                    Row safe = row(time, code, parts.length == 3 ? Long.parseLong(parts[2]) : 0);
                    if (safe.line().equals(line + "\n")) add(safe);
                } catch (IllegalArgumentException | DateTimeParseException | ArithmeticException ignored) {
                    // Nie przekazujemy do raportu uszkodzonego lub nieznanego wiersza.
                }
            }
        }
    }

    private byte[] encode() {
        StringBuilder report = new StringBuilder(bytes);
        for (Row row : rows) report.append(row.line());
        return report.toString().getBytes(StandardCharsets.US_ASCII);
    }

    private boolean prune(long now) throws IOException {
        if (!loaded || (!rows.isEmpty() && rows.getLast().time() > now)) {
            read(now);
            return true;
        }
        boolean expired = false;
        while (!rows.isEmpty() && rows.getFirst().time() <= now - MAX_AGE_MS) {
            bytes -= rows.removeFirst().line().length();
            expired = true;
        }
        return expired;
    }

    void record(long now, Event code, long elapsed) {
        try {
            boolean rewrite = prune(now);
            Row newest = row(now, code, elapsed);
            rewrite |= bytes + newest.line().length() > limit;
            add(newest);
            if (rewrite) Files.write(file.toPath(), encode());
            else Files.write(file.toPath(), newest.line().getBytes(StandardCharsets.US_ASCII),
                    StandardOpenOption.CREATE, StandardOpenOption.APPEND);
            loaded = true;
        } catch (IOException | SecurityException ignored) {
            loaded = false;
            // Awaria dziennika nie może blokować rozmowy.
        }
    }

    byte[] report(long now) throws IOException {
        boolean rewrite = prune(now);
        byte[] report = encode();
        if (rewrite) Files.write(file.toPath(), report);
        loaded = true;
        return report;
    }
}
