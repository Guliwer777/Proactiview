import SwiftUI
#if os(iOS)
import Intents
#else
import AppKit
#endif

struct ProblemReportButton: View {
    let version: String
    #if os(iOS)
    @State private var showingEditor = false
    @AccessibilityFocusState private var reportFocused: Bool
    #else
    @EnvironmentObject private var model: AppModel
    @State private var preparing = false
    @State private var composer: MacReportComposer?
    #endif

    var body: some View {
        #if os(iOS)
        Button(L("help_report_problem")) { showingEditor = true }
            .accessibilityFocused($reportFocused)
            .sheet(isPresented: $showingEditor, onDismiss: { reportFocused = true }) {
                ReportEditor(version: version)
            }
        #else
        Button(L("help_report_problem")) {
            guard !preparing else { return }
            preparing = true
            Task { await prepare() }
        }
        .accessibilityHint(L("help_report_hint"))
        .disabled(preparing)
        #endif
    }

    #if os(macOS)
    @MainActor private func prepare() async {
        do {
            let settings = DiagnosticSettings(model.settings)
            let mail = ReportDraft(version: version, data: try await DiagnosticLog.shared.report(settings: settings))
            let service = MacReportComposer()
            composer = service
            try service.open(mail) { failed in
                preparing = false
                composer = nil
                if failed { model.presentedError = L("help_report_error") }
            }
        } catch {
            preparing = false
            model.presentedError = L("help_report_error")
        }
    }
    #endif
}

private enum ReportError: Error { case unavailable }

struct ReportDraft: Identifiable {
    let id = UUID()
    let version: String
    let data: Data
    #if os(iOS)
    let body: String
    #endif
    let filename = "Proactiview.txt"
    var subject: String {
        #if os(iOS)
        let platform = "iOS"
        #else
        let platform = "macOS"
        #endif
        return "\(L("help_report_problem")) – Proactiview \(version) (\(platform))"
    }
}

#if os(iOS)
private struct ReportEditor: View {
    let version: String
    @EnvironmentObject private var model: AppModel
    @Environment(\.dismiss) private var dismiss
    @State private var details = ""
    @State private var includeLogs = true
    @State private var preparing = false
    @State private var draft: ReportDraft?
    @State private var sharingResult: SharingResult = .cancelled
    @State private var showError = false
    @FocusState private var writing: Bool
    @AccessibilityFocusState(for: .voiceOver) private var editorFocused: Bool

    var body: some View {
        GeometryReader { area in
            ScrollView {
                VStack(alignment: .leading, spacing: 12) {
                    Text(L("help_report_description"))
                        .font(.headline)
                        .accessibilityHidden(true)
                    TextEditor(text: $details)
                        .focused($writing)
                        .scrollContentBackground(.hidden)
                        .padding(8)
                        .frame(height: max(96, min(320, area.size.height - 266)))
                        .background(Color(uiColor: .secondarySystemBackground), in: RoundedRectangle(cornerRadius: 12))
                        .overlay(alignment: .topLeading) {
                            if details.isEmpty {
                                Text(L("help_report_body"))
                                    .foregroundStyle(.secondary)
                                    .padding(.horizontal, 13)
                                    .padding(.vertical, 16)
                                    .allowsHitTesting(false)
                                    .accessibilityHidden(true)
                            }
                        }
                        .accessibilityLabel(L("help_report_description"))
                        .accessibilityHint(L("help_report_body"))
                        .accessibilityFocused($editorFocused)
                    Toggle(L("help_report_include_logs"), isOn: $includeLogs)
                        .toggleStyle(.switch)
                        .frame(minHeight: 44)
                        .disabled(preparing)
                    Button {
                        guard !preparing, draft == nil else { return }
                        preparing = true
                        Task { await prepare() }
                    } label: {
                        Text(L("help_report_mail")).frame(maxWidth: .infinity, minHeight: 34)
                    }
                    .buttonStyle(.borderedProminent)
                    .accessibilityHint(includeLogs ? L("help_report_hint") : "")
                    .disabled(preparing || details.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
                    Button { dismiss() } label: {
                        Text(L("common.cancel"))
                            .frame(maxWidth: .infinity, minHeight: 44)
                            .contentShape(Rectangle())
                    }
                    .keyboardShortcut(.cancelAction)
                    .disabled(preparing)
                }
                .padding(20)
            }
            .scrollDismissesKeyboard(.interactively)
        }
        .onAppear { focusEditor() }
        .interactiveDismissDisabled(preparing)
        .accessibilityAction(.escape) {
            if !preparing { dismiss() }
        }
        .alert(L("common.error"), isPresented: $showError) {
            Button("OK") { focusEditor() }
        } message: {
            Text(L("help_report_error"))
        }
        .sheet(item: $draft, onDismiss: finishSharing) { mail in
            ReportShare(draft: mail) { outcome in
                sharingResult = outcome
                draft = nil
            }
        }
    }

    private func focusEditor() {
        writing = true
        editorFocused = true
    }

    @MainActor private func prepare() async {
        defer { preparing = false }
        do {
            let message = try await ReportDraft.prepare(version: version, body: details, includeLogs: includeLogs) {
                try await DiagnosticLog.shared.report(settings: DiagnosticSettings(model.settings))
            }
            writing = false
            if let url = message.mailLink {
                guard await UIApplication.shared.open(url) else { throw ReportError.unavailable }
                dismiss()
                return
            }
            if let file = message.attachmentURL {
                try message.data.write(to: file, options: [.atomic, .completeFileProtection])
            }
            sharingResult = .cancelled
            draft = message
        } catch {
            showError = true
        }
    }

    private func finishSharing() {
        if includeLogs { try? FileManager.default.removeItem(at: ReportDraft.attachment) }
        switch sharingResult {
        case .completed: dismiss()
        case .cancelled: focusEditor()
        case .failed: showError = true
        }
    }
}

private enum SharingResult { case completed, cancelled, failed }

extension ReportDraft {
    static let attachment = DiagnosticLog.directory.appendingPathComponent("Proactiview.txt")
    var attachmentURL: URL? { data.isEmpty ? nil : Self.attachment }

    static func prepare(version: String, body: String, includeLogs: Bool,
                        loadLogs: () async throws -> Data) async throws -> ReportDraft {
        let data = includeLogs ? try await loadLogs() : Data()
        return ReportDraft(version: version, data: data, body: body)
    }

    // Własny próg zgodności z klientami poczty. Po przekroczeniu przekazujemy pełny plik.
    private static let linkLimit = 16_000

    // Otwieramy domyślną aplikację pocztową. Sam wynik canSendMail nie potwierdza,
    // że systemowy edytor Poczty umożliwi wysłanie wiadomości.
    var mailLink: URL? {
        guard data.count <= Self.linkLimit, body.utf8.count <= Self.linkLimit else { return nil }
        var link = URLComponents()
        link.scheme = "mailto"
        link.path = AppleSupport.email
        let log = String(decoding: data, as: UTF8.self)
        let text = log.isEmpty ? body : body + "\n\n--- Proactiview ---\n" + log
        link.queryItems = [URLQueryItem(name: "subject", value: subject),
                           URLQueryItem(name: "body", value: text)]
        link.percentEncodedQuery = link.percentEncodedQuery?.replacingOccurrences(of: "+", with: "%2B")
        guard let url = link.url, url.absoluteString.utf8.count <= Self.linkLimit else { return nil }
        return url
    }
}

private struct ReportShare: UIViewControllerRepresentable {
    let draft: ReportDraft
    let completed: (SharingResult) -> Void

    func makeUIViewController(context: Context) -> UIActivityViewController {
        var items: [Any] = [MailText(draft)]
        if let file = draft.attachmentURL { items.append(file) }
        let controller = UIActivityViewController(activityItems: items, applicationActivities: nil)
        controller.completionWithItemsHandler = { _, done, _, error in
            completed(error != nil ? .failed : done ? .completed : .cancelled)
        }
        return controller
    }

    func updateUIViewController(_ controller: UIActivityViewController, context: Context) {}

    final class MailText: NSObject, UIActivityItemSource {
        let draft: ReportDraft

        init(_ draft: ReportDraft) { self.draft = draft }

        func activityViewControllerPlaceholderItem(_ activityViewController: UIActivityViewController) -> Any {
            draft.body
        }
        func activityViewController(_ activityViewController: UIActivityViewController,
                                    itemForActivityType activityType: UIActivity.ActivityType?) -> Any? {
            draft.body
        }
        func activityViewController(_ activityViewController: UIActivityViewController,
                                    subjectForActivityType activityType: UIActivity.ActivityType?) -> String {
            draft.subject
        }
        @available(iOS 18.0, *)
        func activityViewControllerShareRecipients(_ activityViewController: UIActivityViewController) -> [INPerson] {
            let address = INPersonHandle(value: AppleSupport.email, type: .emailAddress)
            return [INPerson(personHandle: address, nameComponents: nil, displayName: "Proactiview",
                             image: nil, contactIdentifier: nil, customIdentifier: nil)]
        }
    }
}
#else
@MainActor
private final class MacReportComposer: NSObject, NSSharingServiceDelegate {
    private var service: NSSharingService?
    private var attachment: URL?
    private var completion: ((Bool) -> Void)?

    func open(_ mail: ReportDraft, completed: @escaping (Bool) -> Void) throws {
        guard let service = NSSharingService(named: .composeEmail) else { throw ReportError.unavailable }
        let url = DiagnosticLog.directory.appendingPathComponent(mail.filename)
        try mail.data.write(to: url, options: .atomic)
        let items: [Any] = [L("help_report_body") + "\n\n", url]
        guard service.canPerform(withItems: items) else {
            try? FileManager.default.removeItem(at: url)
            throw ReportError.unavailable
        }
        attachment = url
        completion = completed
        self.service = service
        service.delegate = self
        service.recipients = [AppleSupport.email]
        service.subject = mail.subject
        service.perform(withItems: items)
    }

    func sharingService(_ sharingService: NSSharingService, didShareItems items: [Any]) {
        finish(failed: false)
    }

    func sharingService(_ sharingService: NSSharingService, didFailToShareItems items: [Any], error: Error) {
        finish(failed: (error as NSError).code != NSUserCancelledError)
    }

    private func finish(failed: Bool) {
        if let attachment { try? FileManager.default.removeItem(at: attachment) }
        self.attachment = nil
        service = nil
        completion?(failed)
        completion = nil
    }
}
#endif
