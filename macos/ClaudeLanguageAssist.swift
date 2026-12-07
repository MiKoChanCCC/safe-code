import AppKit
import ApplicationServices

private struct ClaudeLabel {
    let text: String
    let bounds: CGRect
    let coversOriginal: Bool
}

// AX positions use a top-left origin on the primary screen, including for windows on other screens.
private func readClaudeControls(_ pid: pid_t, translations: [String:String],
                                settings: [String:String]) -> (CGRect, [ClaudeLabel])? {
    let app = AXUIElementCreateApplication(pid)
    AXUIElementSetMessagingTimeout(app, 0.18)
    AXUIElementSetAttributeValue(app, "AXManualAccessibility" as CFString, kCFBooleanTrue)
    func value(_ element: AXUIElement, _ key: String) -> CFTypeRef? {
        var result: CFTypeRef?
        return AXUIElementCopyAttributeValue(element, key as CFString, &result) == .success ? result : nil
    }
    func bounds(_ element: AXUIElement) -> CGRect? {
        guard let p = value(element, kAXPositionAttribute), CFGetTypeID(p) == AXValueGetTypeID(),
              let s = value(element, kAXSizeAttribute), CFGetTypeID(s) == AXValueGetTypeID() else { return nil }
        var point = CGPoint.zero, size = CGSize.zero
        guard AXValueGetValue(p as! AXValue, .cgPoint, &point), AXValueGetValue(s as! AXValue, .cgSize, &size),
              size.width > 0, size.height > 0 else { return nil }
        return CGRect(origin: point, size: size)
    }
    guard let raw = value(app, kAXFocusedWindowAttribute), CFGetTypeID(raw) == AXUIElementGetTypeID() else { return nil }
    let window = raw as! AXUIElement
    guard let frame = bounds(window) else { return nil }
    let roles: Set<String> = ["AXButton","AXPopUpButton","AXRadioButton","AXMenuButton","AXCheckBox","AXLink","AXTab"]
    let skip: Set<String> = ["AXTextArea","AXTextField","AXImage","AXTable","AXCell"]
    var pending = [(window,false)], index = 0, found: [ClaudeLabel] = []
    while index < pending.count && index < 1000 && found.count < 100 {
        let (element,inSettings) = pending[index]
        index += 1
        guard let role = value(element, kAXRoleAttribute) as? String, !skip.contains(role) else { continue }
        let title = value(element,kAXTitleAttribute) as? String
        let description = value(element,kAXDescriptionAttribute) as? String
        let inside = inSettings || (role == "AXGroup" || role == "AXDialog") &&
            (title == "Settings" || description == "Settings")
        if roles.contains(role) || inside && role == "AXStaticText" {
            let words = [title, description, role == "AXStaticText" ? value(element,kAXValueAttribute) as? String : nil]
            let text = words.compactMap { entry in
                entry.flatMap { name in inside ? settings[name] ?? translations[name] : translations[name] }
            }.first
            if let text, let rect = bounds(element),
               frame.contains(CGPoint(x:rect.midX,y:rect.midY)) {
                found.append(ClaudeLabel(text:text,bounds:rect,coversOriginal:inside))
            }
        }
        if role != "AXStaticText" && (inside || !roles.contains(role)) {
            var children: CFArray?
            if pending.count < 1000, AXUIElementCopyAttributeValues(element,kAXChildrenAttribute as CFString,0,
                    min(120,1000-pending.count),&children) == .success, let nodes = children as? [AXUIElement] {
                pending.append(contentsOf:nodes.map { ($0,inside) })
            }
        }
    }
    return (frame, found)
}

private final class ClaudeBadgePanel: NSPanel {
    override var canBecomeKey: Bool { false }
    override var canBecomeMain: Bool { false }
}

@MainActor final class ClaudeLanguageAssist {
    private let worker = DispatchQueue(label:"org.safecode.language-controls",qos:.utility)
    private var timer: Timer?
    private var observer: NSObjectProtocol?
    private var panels: [NSPanel] = []
    private var busy = false, generation = 0
    private let labels: [String:String]
    private var settings: [String:String] = [:]
    init() {
        let file = Bundle.main.url(forResource:"client-language-labels",withExtension:"json")
        labels = file.flatMap { try? Data(contentsOf:$0) }.flatMap { try? JSONDecoder().decode([String:String].self,from:$0) } ?? [:]
    }
    func enableError() -> String? {
        if labels.isEmpty { return "中文标注词库缺失，请重新安装 SafeCode。" }
        let options = [kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String:true] as CFDictionary
        return AXIsProcessTrustedWithOptions(options) ? nil : "请在系统设置的「隐私与安全性 → 辅助功能」中允许 Safe Code，然后回来启用中文标注。"
    }
    func loadSettingsCatalog(_ directory: URL) {
        let path = directory.appendingPathComponent("client-language-settings.json")
        settings = (try? Data(contentsOf:path)).flatMap { try? JSONDecoder().decode([String:String].self,from:$0) } ?? [:]
        generation += 1
        refresh()
    }
    func setEnabled(_ enabled: Bool) {
        if enabled == (timer != nil) { return }
        generation += 1
        if !enabled {
            timer?.invalidate(); timer = nil
            if let observer { NSWorkspace.shared.notificationCenter.removeObserver(observer) }
            observer = nil
            for p in panels { p.close() }; panels.removeAll()
            return
        }
        observer = NSWorkspace.shared.notificationCenter.addObserver(forName:NSWorkspace.didActivateApplicationNotification,
            object:nil,queue:.main) { [weak self] _ in Task { @MainActor in self?.changedFocus() } }
        timer = Timer.scheduledTimer(withTimeInterval:0.75,repeats:true) { [weak self] _ in Task { @MainActor in self?.refresh() } }
        refresh()
    }
    private func changedFocus() {
        generation += 1
        for p in panels { p.orderOut(nil) }
        refresh()
    }
    private func target() -> NSRunningApplication? {
        guard let app = NSWorkspace.shared.frontmostApplication, app.bundleIdentifier == "com.anthropic.claudefordesktop",
              app.bundleURL?.standardizedFileURL == NSWorkspace.shared.urlForApplication(withBundleIdentifier:"com.anthropic.claudefordesktop")?.standardizedFileURL else { return nil }
        return app
    }
    private func refresh() {
        guard timer != nil, let app = target(), AXIsProcessTrusted() else {
            for p in panels where p.isVisible { p.orderOut(nil) }; return
        }
        guard !busy else { return }
        busy = true
        let pid = app.processIdentifier, labels = labels, settings = settings, token = generation
        worker.async { [weak self] in
            let result = readClaudeControls(pid, translations:labels,settings:settings)
            DispatchQueue.main.async {
                guard let self else { return }
                self.busy = false
                if self.timer != nil, self.generation == token, self.target()?.processIdentifier == pid { self.draw(result) }
            }
        }
    }
    private func draw(_ result: (CGRect,[ClaudeLabel])?) {
        var used: [CGRect] = []
        if let (frame, labels) = result, let top = NSScreen.screens.first?.frame.maxY {
            // Prefer the actual text node over an accessibility label on a surrounding button.
            for item in labels.sorted(by:{ $0.bounds.width*$0.bounds.height < $1.bounds.width*$1.bounds.height }) {
                let f = item.bounds
                let font = NSFont.systemFont(ofSize:item.coversOriginal ? 13 : 11,weight:.medium)
                let w = ceil((item.text as NSString).size(withAttributes:[.font:font]).width)+10
                let x = min(frame.maxX-w-2, f.width > 135 ? f.maxX-w-6 : f.maxX+3)
                let rect = item.coversOriginal
                    ? CGRect(x:f.minX,y:top-f.maxY,width:f.width,height:f.height).integral
                    : CGRect(x:x, y:top-f.midY-8, width:w, height:16).integral
                guard !used.contains(where:{$0.intersects(rect)}) else { continue }
                let i = used.count; used.append(rect)
                if panels.count == i {
                    let p = ClaudeBadgePanel(contentRect:.zero,styleMask:[.borderless,.nonactivatingPanel],backing:.buffered,defer:false)
                    p.level = .floating; p.ignoresMouseEvents = true; p.isReleasedWhenClosed = false
                    p.collectionBehavior = [.canJoinAllSpaces,.fullScreenAuxiliary,.ignoresCycle]
                    p.backgroundColor = .clear; p.isOpaque = false; p.hasShadow = false
                    let label = NSTextField(wrappingLabelWithString:""); label.alignment = .center
                    label.font = .systemFont(ofSize:11,weight:.medium); label.textColor = .labelColor
                    label.wantsLayer = true; label.layer?.cornerRadius = 4; label.layer?.masksToBounds = true
                    p.contentView = label; panels.append(p)
                }
                let p = panels[i]
                if let v = p.contentView as? NSTextField {
                    v.stringValue = item.text; v.font = font
                    v.alignment = item.coversOriginal && f.width > 120 ? .left : .center
                    v.drawsBackground = true
                    v.backgroundColor = item.coversOriginal ? .textBackgroundColor : .windowBackgroundColor
                    v.layer?.cornerRadius = item.coversOriginal ? 0 : 4
                }
                if p.frame != rect { p.setFrame(rect,display:true) }
                if !p.isVisible { p.orderFrontRegardless() }
            }
        }
        for p in panels.dropFirst(used.count) where p.isVisible { p.orderOut(nil) }
    }
}
