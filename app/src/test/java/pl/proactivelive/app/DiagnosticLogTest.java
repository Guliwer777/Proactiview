package pl.proactivelive.app;

import static org.junit.Assert.*;
import static pl.proactivelive.app.DiagnosticLog.Event.*;

import org.junit.Rule;
import org.junit.Test;
import org.junit.rules.TemporaryFolder;
import org.w3c.dom.Element;

import java.io.File;
import java.nio.charset.StandardCharsets;
import java.nio.file.Files;
import java.time.Instant;

import javax.xml.parsers.DocumentBuilderFactory;

public final class DiagnosticLogTest {
    @Rule public final TemporaryFolder folder = new TemporaryFolder();
    private static final long NOW = Instant.parse("2026-01-03T00:00:00Z").toEpochMilli();

    @Test
    public void launchAndReportBothPurgeEventsAtThe24HourBoundary() throws Exception {
        File file = folder.newFile();
        DiagnosticLog log = new DiagnosticLog(file);
        log.record(NOW, APP_START, 0);
        log.record(NOW + 1, CONNECTED_MS, 159);
        long later = NOW + 24 * 60 * 60 * 1000L;
        DiagnosticLog relaunched = new DiagnosticLog(file);
        relaunched.record(later, FOREGROUND, 0);
        String text = new String(Files.readAllBytes(file.toPath()), StandardCharsets.UTF_8);
        assertFalse(text.contains("APP_START"));
        assertTrue(text.contains("CONNECTED_MS 159"));
        byte[] report = relaunched.report(later + 1);
        assertArrayEquals(Files.readAllBytes(file.toPath()), report);
        assertEquals(Instant.ofEpochMilli(later) + " FOREGROUND\n", new String(report, StandardCharsets.UTF_8));
    }

    @Test
    public void sizeLimitDropsOnlyWholeOldestRowsAtWriteAndOnRestart() throws Exception {
        File file = folder.newFile();
        String old = Instant.ofEpochMilli(NOW) + " API_ERROR\n";
        String latest = Instant.ofEpochMilli(NOW + 1) + " CONNECTED_MS 123\n";
        DiagnosticLog small = new DiagnosticLog(file, old.length() + latest.length() - 1);
        small.record(NOW, API_ERROR, 0);
        small.record(NOW + 1, CONNECTED_MS, 123);
        assertEquals(latest, new String(Files.readAllBytes(file.toPath()), StandardCharsets.UTF_8));

        Files.write(file.toPath(), (old.repeat(1_000_000 / old.length() + 1) + latest).getBytes(StandardCharsets.UTF_8));
        byte[] report = new DiagnosticLog(file).report(NOW + 1);
        assertTrue(report.length <= 1_000_000 && report.length + old.length() > 1_000_000);
        assertArrayEquals(Files.readAllBytes(file.toPath()), report);
        assertTrue(new String(report, StandardCharsets.UTF_8).endsWith(latest));
    }

    @Test
    public void malformedAndUnknownDataIsExcludedFromTheReportAndLocalLog() throws Exception {
        File file = folder.newFile();
        String time = Instant.ofEpochMilli(NOW).toString();
        Files.write(file.toPath(), (time + " UNKNOWN\n" + time + " APP_START synthetic\n"
                + time + " CONNECTED_MS invalid\n" + time + " CONNECTED_MS 999999999\n"
                + time + " BACKGROUND\n" + Instant.ofEpochMilli(NOW + 1) + " FOREGROUND\n").getBytes(StandardCharsets.UTF_8));
        byte[] report = new DiagnosticLog(file).report(NOW);
        assertEquals(time + " BACKGROUND\n", new String(report, StandardCharsets.UTF_8));
        assertArrayEquals(Files.readAllBytes(file.toPath()), report);
    }

    @Test
    public void attachmentProviderRequiresAnExplicitUriGrant() throws Exception {
        DocumentBuilderFactory factory = DocumentBuilderFactory.newInstance();
        factory.setFeature("http://apache.org/xml/features/disallow-doctype-decl", true);
        var providers = factory.newDocumentBuilder().parse(new File("src/main/AndroidManifest.xml"))
                .getElementsByTagName("provider");
        for (int i = 0; i < providers.getLength(); i++) {
            Element provider = (Element) providers.item(i);
            if (!".ReportProvider".equals(provider.getAttribute("android:name"))) continue;
            assertEquals("false", provider.getAttribute("android:exported"));
            assertEquals("true", provider.getAttribute("android:grantUriPermissions"));
            assertEquals("${applicationId}.diagnostics", provider.getAttribute("android:authorities"));
            return;
        }
        fail("Brak dostawcy załączników");
    }
}
