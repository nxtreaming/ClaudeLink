import Foundation

@MainActor enum FingerprintBrowser {
    struct Status: Decodable {
        struct Component: Decodable { let Supported: Bool; let Installed: Bool; let Bytes: Int64 }
        struct Saved: Decodable { let Id: UUID? }
        let Kernel: Component
        let Environment: Saved?
        let ProfilePath: String?
    }
    struct Progress: Decodable { let Stage: String; let Bytes: Int64; let Total: Int64 }
    private struct Launch: Decodable { let Executable: String; let Arguments: [String]; let Configuration: String }
    private struct Failure: Decodable { let Error: String }

    static func status() async throws -> Status {
        let data = try await Bridge.call(["operation":"browser-kernel-status", "root":AppPaths.root.path])
        return try JSONDecoder().decode(Status.self,from:data)
    }

    static func install(_ port: Int?, started: (Process) -> Void, progress: (Progress) -> Void) async throws {
        var request: [String:Any] = ["operation":"install-browser-kernel", "root":AppPaths.root.path]
        if let port { request["proxyPort"] = port }
        let input = Pipe(), output = Pipe()
        let helper = Process(); helper.executableURL = URL(fileURLWithPath:Bridge.executable)
        helper.standardInput = input; helper.standardOutput = output; helper.standardError = FileHandle.nullDevice
        try helper.run()
        started(helper)
        try input.fileHandleForWriting.write(contentsOf:JSONSerialization.data(withJSONObject:request))
        try input.fileHandleForWriting.close()
        var failure: String?
        for try await line in output.fileHandleForReading.bytes.lines {
            let bytes = Data(line.utf8)
            if let state = try? JSONDecoder().decode(Progress.self,from:bytes) { progress(state) }
            else if let reply = try? JSONDecoder().decode(Failure.self,from:bytes) { failure=reply.Error }
        }
        helper.waitUntilExit()
        if let failure { throw ClientError.message(failure) }
        guard helper.terminationStatus == 0 else { throw ClientError.message("内核下载已中止，可以重新打开重试。") }
    }

    private static func requireIdle(_ path: URL) async throws {
        let idle = await Task.detached { TemporaryData.isBrowserProfileIdle(path) }.value
        guard let idle else { throw ClientError.message("暂时无法确认浏览器状态，请稍后重试。") }
        guard idle else { throw ClientError.message("指纹环境仍在使用，请用 ⌘Q 退出浏览器。") }
    }

    static func open(_ language: String, port: Int?) async throws {
        if let profile = try await status().ProfilePath { try await requireIdle(URL(fileURLWithPath:profile)) }
        var request: [String:Any] = ["operation":"fingerprint-launch", "root":AppPaths.root.path, "language":language]
        if let port { request["proxyPort"] = port }
        let data = try await Bridge.call(request)
        let command = try JSONDecoder().decode(Launch.self,from:data)
        let process = Process(); process.executableURL = URL(fileURLWithPath:command.Executable)
        process.arguments = command.Arguments
        process.standardOutput = FileHandle.nullDevice; process.standardError = FileHandle.nullDevice
        var env = ProcessInfo.processInfo.environment.filter { !$0.key.hasPrefix("CAMOU_CONFIG") && !$0.key.hasPrefix("CAMOU_PREFS") }
        env["CAMOU_CONFIG_1"] = command.Configuration
        process.environment = env
        try process.run()
    }

    static func delete() async throws {
        guard let profilePath = try await status().ProfilePath else { return }
        let profile = URL(fileURLWithPath:profilePath)
        try await requireIdle(profile)
        let root = AppPaths.root.appendingPathComponent("fingerprint-environment")
        guard TemporaryData.remove(profile,under:root,prefix:"") else { throw ClientError.message("指纹环境仍被占用，请关闭浏览器后重试。") }
        _ = try await Bridge.call(["operation":"fingerprint-forget", "root":AppPaths.root.path])
    }
}
