import AppKit
import Foundation

@MainActor enum Launcher {
    static func desktop(_ settings: Settings) throws {
        let path = settings.DesktopPath.isEmpty ? NSWorkspace.shared.urlForApplication(withBundleIdentifier:"com.anthropic.claudefordesktop")?.path ?? "/Applications/Claude.app" : settings.DesktopPath
        guard FileManager.default.fileExists(atPath:path), path.hasSuffix(".app") else { throw ClientError.message("未找到官方 Claude 桌面应用，请安装后选择 Claude.app。") }
        var components = URLComponents(); components.scheme="claude"; components.host="code"; components.path="/new"; components.queryItems=[URLQueryItem(name:"folder",value:settings.ProjectDirectory)]
        NSWorkspace.shared.open([components.url!],withApplicationAt:URL(fileURLWithPath:path),configuration:NSWorkspace.OpenConfiguration())
    }
    static func cli(_ settings: Settings) throws {
        let path = settings.ClaudePath.isEmpty ? [FileManager.default.homeDirectoryForCurrentUser.path+"/.local/bin/claude","/opt/homebrew/bin/claude","/usr/local/bin/claude"].first(where:FileManager.default.isExecutableFile(atPath:)) ?? "" : settings.ClaudePath
        guard FileManager.default.isExecutableFile(atPath:path) else { throw ClientError.message("未找到 Claude Code CLI，请选择 claude 可执行文件。") }
        let proxy="http://127.0.0.1:\(settings.ProxyPort)", language=settings.ProcessLanguage.replacingOccurrences(of:"-",with:"_")+".UTF-8"
        let script = "#!/bin/sh\ncd "+shellQuote(settings.ProjectDirectory)+" || exit 1\nHTTP_PROXY="+shellQuote(proxy)+" HTTPS_PROXY="+shellQuote(proxy)+" ALL_PROXY="+shellQuote(proxy)+" LANG="+shellQuote(language)+" LC_ALL="+shellQuote(language)+" "+shellQuote(path)+"\n"
        let url = AppPaths.root.appendingPathComponent("launch-cli.command"); try AppPaths.write(Data(script.utf8),to:url,mode:0o700); NSWorkspace.shared.open(url)
    }
    static func selectBrowser(_ preference: String) throws -> (id: String, executable: String) {
        let chrome="/Applications/Google Chrome.app/Contents/MacOS/Google Chrome", edge="/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge"
        let id = ["chrome","edge"].contains(preference) ? preference : (FileManager.default.isExecutableFile(atPath:chrome) ? "chrome" : "edge")
        let executable = id == "edge" ? edge : chrome
        guard FileManager.default.isExecutableFile(atPath:executable) else { throw ClientError.message("请安装所选的 Chrome 或 Edge 浏览器。") }
        return (id, executable)
    }
    static func prepareBrowserProfile(_ profile: URL, language: String) throws {
        let languages = language + "," + (language.split(separator:"-").first.map(String.init) ?? "en")
        let prefs = ["intl":["accept_languages":languages,"selected_languages":languages]]
        try AppPaths.write(JSONSerialization.data(withJSONObject:prefs),to:profile.appendingPathComponent("Default/Preferences"))
    }
    static func browser(_ settings: Settings, login: Bool = false) async throws -> Bool {
        let executable = try selectBrowser(settings.CheckBrowser).executable
        let browserId = UUID().uuidString
        let profile = AppPaths.root.appendingPathComponent("browser-"+browserId)
        let language = settings.ProcessLanguage
        try prepareBrowserProfile(profile, language:language)
        let process=Process(); process.executableURL=URL(fileURLWithPath:executable)
        process.arguments=["--user-data-dir="+profile.path,"--lang="+language,"--accept-lang="+language+",en","--no-first-run","--no-default-browser-check","--disable-background-mode","--disable-quic","--force-webrtc-ip-handling-policy=disable_non_proxied_udp","--proxy-server=http://127.0.0.1:\(settings.ProxyPort)","--new-window"]
        if !login { process.arguments! += ["--remote-debugging-port=0","--remote-debugging-address=127.0.0.1"] }
        process.arguments!.append(login ? Web.claudeLoginURL : "about:blank")
        process.standardOutput=FileHandle.nullDevice; process.standardError=FileHandle.nullDevice
        do { try process.run() }
        catch { TemporaryData.remove(profile, under: AppPaths.root, prefix: "browser-"); throw error }
        let monitor = Process()
        monitor.executableURL = Bundle.main.bundleURL.appendingPathComponent("Contents/Helpers/ClaudeLinkHost")
        monitor.arguments = ["--watch-browser", browserId]
        monitor.standardOutput = FileHandle.nullDevice; monitor.standardError = FileHandle.nullDevice
        do { try monitor.run() }
        catch { Task.detached { await TemporaryData.watchBrowser(browserId) } }
        return login ? false : try await BrowserPrivacy.configure(profile)
    }
}
