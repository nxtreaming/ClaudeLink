import Foundation

@MainActor enum BrowserEnvironment {
    struct Identity: Codable {
        var id: UUID?
        var browser: String
        var language: String
        var preset: Int

        var description: String {
            "已保存 · \(browser == "chrome" ? "Chrome" : "Edge") · \(language) · 缩放 \(BrowserEnvironment.presets[preset].scale)%"
        }
    }

    static let presets: [(width:Int,height:Int,scale:Int)] = [(1280,800,100), (1360,850,110), (1240,820,120),
                                                              (1280,840,125), (1200,800,133), (1120,760,150)]
    private static var root: URL { AppPaths.root.appendingPathComponent("browser-environment") }
    private static var identityFile: URL { root.appendingPathComponent("identity.json") }
    static func profile(_ identity: Identity) -> URL { root.appendingPathComponent(identity.id!.uuidString) }

    private static func validatePath(_ url: URL) throws {
        guard url.resolvingSymlinksInPath().path == url.standardizedFileURL.path else {
            throw ClientError.message("独立浏览器环境的路径无效。")
        }
    }

    static func load() throws -> Identity? {
        try validatePath(root)
        try validatePath(identityFile)
        guard FileManager.default.fileExists(atPath:identityFile.path) else { return nil }
        let identity = try JSONDecoder().decode(Identity.self, from:Data(contentsOf:identityFile))
        guard presets.indices.contains(identity.preset) else { throw ClientError.message("独立浏览器环境记录无法读取。") }
        if identity.id != nil {
            guard ["chrome","edge"].contains(identity.browser), ["en-US","zh-CN","ja-JP","en-GB"].contains(identity.language) else {
                throw ClientError.message("独立浏览器环境记录无法读取。")
            }
            try validatePath(profile(identity))
        }
        return identity
    }

    static func prepare(_ current: Identity?, browser: String, language: String) throws -> Identity {
        if let current, current.id != nil, FileManager.default.fileExists(atPath:profile(current).path) { return current }
        let choices = presets.indices.filter { $0 != current?.preset }
        let identity = Identity(id:UUID(), browser:browser, language:language, preset:choices.randomElement()!)
        try AppPaths.write(JSONEncoder().encode(identity), to:identityFile)
        try Launcher.prepareBrowserProfile(profile(identity), language:identity.language)
        return identity
    }

    static func arguments(_ identity: Identity, proxyPort: Int?) -> [String] {
        let preset = presets[identity.preset]
        let base = identity.language.split(separator:"-").first.map(String.init) ?? "en"
        var result = ["--user-data-dir="+profile(identity).path, "--lang="+identity.language, "--accept-lang="+identity.language+","+base,
                      "--no-first-run", "--no-default-browser-check", "--disable-background-mode", "--disable-sync", "--disable-quic",
                      "--force-webrtc-ip-handling-policy=disable_non_proxied_udp", "--disk-cache-size=67108864",
                      "--force-device-scale-factor=\(Double(preset.scale)/100)", "--window-size=\(preset.width),\(preset.height)"]
        if let proxyPort { result.append("--proxy-server=http://127.0.0.1:\(proxyPort)") }
        return result + ["--new-window", "about:blank"]
    }

    private static func requireIdle(_ identity: Identity) async throws {
        let directory = profile(identity)
        let idle = await Task.detached { TemporaryData.isBrowserProfileIdle(directory) }.value
        guard let idle else { throw ClientError.message("暂时无法确认浏览器状态，请稍后重试。") }
        guard idle else { throw ClientError.message("独立环境仍在使用，请用 ⌘Q 退出对应浏览器后重试。") }
    }

    static func open(_ settings: Settings, proxyPort: Int?) async throws {
        let current = try load()
        let saved = current.flatMap { item in item.id != nil && FileManager.default.fileExists(atPath:profile(item).path) ? item : nil }
        let browser = try Launcher.selectBrowser(saved?.browser ?? settings.CheckBrowser)
        if let saved { try await requireIdle(saved) }
        let identity = try prepare(current, browser:browser.id, language:settings.ProcessLanguage)
        let process = Process(); process.executableURL = URL(fileURLWithPath:browser.executable)
        process.arguments = arguments(identity, proxyPort:proxyPort)
        process.standardOutput = FileHandle.nullDevice; process.standardError = FileHandle.nullDevice
        try process.run()
    }

    static func delete() async throws {
        guard var identity = try load(), identity.id != nil else { return }
        try await requireIdle(identity)
        guard TemporaryData.remove(profile(identity), under:root, prefix:"") else {
            throw ClientError.message("独立环境尚未删除，请检查文件权限。")
        }
        identity.id = nil; identity.browser = ""; identity.language = ""
        try AppPaths.write(JSONEncoder().encode(identity), to:identityFile)
    }
}
