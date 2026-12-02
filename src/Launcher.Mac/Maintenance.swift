import AppKit
import SwiftUI

struct DiagnosisFacts: Encodable, Hashable {
    var ApiCode: Int
    var WebCode: Int
    var SignInCode: Int
    var OAuthCode: Int
    var ApiFailure: String
    var Connected: Bool
    var HasReport: Bool
    var StartFailed: Bool
    var RecoveryPending: Bool
    var StrictPending: Bool
    var HasNodes: Bool
    var ApiReachable: Bool?
    var ExitVerified: Bool? = nil
}

struct DiagnosisReply: Decodable {
    struct Guidance: Decodable { let Title: String; let Detail: String; let Action: String; let Button: String }
    let Advice: Guidance
    let Summary: String

    static func read(_ facts: DiagnosisFacts) async throws -> DiagnosisReply {
        let value=try JSONSerialization.jsonObject(with:JSONEncoder().encode(facts))
        let data=try await Bridge.call(["operation":"connection-diagnosis","facts":value,"version":BuildInfo.version])
        return try JSONDecoder().decode(DiagnosisReply.self,from:data)
    }
}

extension AppState {
    var diagnosisFacts: DiagnosisFacts {
        let pending = !connected && FileManager.default.fileExists(atPath:AppPaths.root.appendingPathComponent("pending-session.json").path)
        return DiagnosisFacts(ApiCode:report?.apiCode ?? 0, WebCode:report?.webCode ?? 0, SignInCode:report?.signInCode ?? 0,
            OAuthCode:report?.oauthCode ?? 0, ApiFailure:report?.apiFailure ?? "", Connected:connected, HasReport:report != nil,
            StartFailed:connectionStartFailed, RecoveryPending:pending, StrictPending:settings.StrictChecks && report?.strictReady == false,
            HasNodes:!settings.Nodes.isEmpty, ApiReachable:report?.apiReachable, ExitVerified:report?.validIP)
    }

    func applyDiagnosis(_ action: String) {
        switch action {
        case "restore": disconnect()
        case "add":
            editingNode=nil
            editor=""
            editorName=""
            showingNode=true
        case "retry": run(false)
        case "nodes":
            if connected { disconnect(showNodes:true) } else { page="节点管理" }
        case "browser":
            guard connected else { return }
            Task {
                do {
                    _ = try await Launcher.browser(settings,login:true)
                    log("已通过本次代理打开 Claude 登录页。")
                } catch { fail(error.localizedDescription) }
            }
        case "status": NSWorkspace.shared.open(URL(string:"https://status.claude.com/")!)
        case "help": NSWorkspace.shared.open(URL(string:"https://code.claude.com/docs/en/troubleshooting")!)
        default: break
        }
    }
}

struct DiagnosisPanel: View {
    @ObservedObject var model: AppState
    @State private var copied=false
    @State private var failed=false

    var body: some View {
        let facts=model.diagnosisFacts
        VStack(alignment:.leading,spacing:0) {
            if let diagnosis=model.diagnosisReply {
                Card {
                    VStack(alignment:.leading,spacing:5) {
                        Text(diagnosis.Advice.Title).font(.system(size:16,weight:.semibold))
                        Text(diagnosis.Advice.Detail).foregroundStyle(Palette.color("Muted"))
                    }
                    HStack {
                        if !diagnosis.Advice.Action.isEmpty {
                            Button(model.connected && diagnosis.Advice.Action == "nodes" ? "断开并查看节点" : diagnosis.Advice.Button) {
                                model.applyDiagnosis(diagnosis.Advice.Action)
                            }
                                .buttonStyle(.borderedProminent)
                                .disabled(model.busy || model.nodeTesting)
                        }
                        Button(copied ? "已复制诊断摘要" : "复制诊断摘要") {
                            NSPasteboard.general.clearContents()
                            copied=NSPasteboard.general.setString(diagnosis.Summary,forType:.string)
                        }
                    }
                }
            } else {
                Card {
                    if failed {
                        Text("无法读取诊断建议，请重新检测。").foregroundStyle(Palette.color("Warning"))
                    } else {
                        ProgressView("正在整理诊断建议…")
                    }
                }
            }
        }.task(id:facts) {
            copied=false
            failed=false
            model.diagnosisReply=nil
            let value=try? await DiagnosisReply.read(facts)
            if !Task.isCancelled { model.diagnosisReply=value; failed=value == nil }
        }
    }
}

struct ClaudeProbeResult: Decodable {
    let State: String
    let Text: String
    var reachable: Bool { State == "reachable" }
    var level: Level {
        switch State {
        case "reachable": .success
        case "response","timeout": .warning
        case "invalid","tls","failed": .error
        default: .pending
        }
    }
}

struct ClaudeProbeView: View {
    @ObservedObject var model: AppState
    @Environment(\.dismiss) private var dismiss
    @State private var picked: Set<String>
    @State private var search=""
    @State private var onlyPicked=false
    @State private var results: [String:ClaudeProbeResult]=[:]
    @State private var task: Task<Void,Never>?
    @State private var message=""
    let limit=12

    init(model: AppState) {
        self.model=model
        let ids=Set(model.settings.ClaudeProbeNodeIds ?? []).intersection(model.settings.Nodes.map(\.Id))
        _picked=State(initialValue:ids.isEmpty ? Set([model.settings.SelectedNodeId].compactMap { $0 }) : ids)
        if model.previewMode && model.previewClaudeEmpty { _search=State(initialValue:"无匹配测试") }
        if model.previewMode && model.previewClaudeResults {
            let nodes=model.settings.Nodes.filter { ids.contains($0.Id) }.prefix(3)
            let samples=[ClaudeProbeResult(State:"reachable",Text:"API 可达 · HTTP 401 · 282 ms"),
                         ClaudeProbeResult(State:"timeout",Text:"连接超时"),
                         ClaudeProbeResult(State:"tls",Text:"TLS 或证书校验失败")]
            _results=State(initialValue:Dictionary(uniqueKeysWithValues:zip(nodes,samples).map { ($0.0.Id,$0.1) }))
            _onlyPicked=State(initialValue:true)
            _message=State(initialValue:"界面示例 · 1 个节点 API 可达")
        }
    }

    private var visible: [ProxyNode] {
        model.settings.Nodes.filter { (!onlyPicked || picked.contains($0.Id)) &&
            (search.isEmpty || $0.Name.localizedCaseInsensitiveContains(search)) }
    }

    var body: some View {
        VStack(alignment:.leading,spacing:12) {
            Text("Claude 专项检测").font(.system(size:22,weight:.semibold))
            Text("选最多 12 个常用节点，对比 Claude API 的 HTTPS 响应和延迟。").foregroundStyle(Palette.color("Muted"))
            HStack {
                InputField("搜索节点名称",text:$search)
                Toggle("仅显示已选",isOn:$onlyPicked)
            }
            ScrollView {
                LazyVStack(spacing:0) {
                    ForEach(visible) { node in
                        HStack(spacing:10) {
                            Toggle(isOn:Binding(get:{picked.contains(node.Id)},set:{ value in
                                if value { picked.insert(node.Id) } else { picked.remove(node.Id) }
                                message=""
                            })) {
                                VStack(alignment:.leading,spacing:4) {
                                    Text(node.Name).fontWeight(.semibold).lineLimit(1).help(node.Name)
                                    if let result=results[node.Id] {
                                        Text(result.Text).font(.system(size:12)).foregroundStyle(result.level.color)
                                    }
                                }
                            }.disabled(task != nil || (!picked.contains(node.Id) && picked.count >= limit))
                            Spacer()
                            if results[node.Id]?.reachable == true && picked.contains(node.Id) {
                                Button("使用此节点") { savePicks(); model.selectNode(node); model.page="工作台"; dismiss() }.disabled(task != nil)
                            }
                        }.padding(.horizontal,12).padding(.vertical,8)
                        Divider()
                    }
                }
            }
            .overlay {
                if visible.isEmpty {
                    VStack(spacing:8) {
                        Text("没有符合条件的节点").foregroundStyle(Palette.color("Muted"))
                        Button("清空筛选") { search=""; onlyPicked=false }
                    }
                }
            }
            .overlay(RoundedRectangle(cornerRadius:8).strokeBorder(Palette.color("Line")).allowsHitTesting(false))
            Text(message.isEmpty ? "已选 \(picked.count) / \(limit) 个节点" : message).foregroundStyle(Palette.color("Muted"))
            if results.values.contains(where: { $0.Text.contains("HTTP 401") }) {
                Text("HTTP 401 表示 API 已响应，账户授权需在 Claude 客户端确认。")
                    .font(.system(size:12)).foregroundStyle(Palette.color("Muted"))
            }
            HStack {
                Spacer()
                Button("关闭") { savePicks(); dismiss() }.keyboardShortcut(.cancelAction).disabled(task != nil)
                Button(task == nil ? "开始检测" : "取消检测") { start() }.buttonStyle(.borderedProminent)
                    .disabled(task == nil && (picked.isEmpty || picked.count > limit))
            }
        }.padding(24).frame(width:560,height:490).background(Palette.color("Surface")).interactiveDismissDisabled(task != nil)
    }

    private func savePicks() {
        model.settings.ClaudeProbeNodeIds=model.settings.Nodes.map(\.Id).filter { picked.contains($0) }
        model.saveQuietly()
    }

    private func start() {
        if let task { message="正在取消检测…"; task.cancel(); return }
        guard !model.connected && !model.busy && !model.nodeTesting else { return }
        let nodes=model.settings.Nodes.filter { picked.contains($0.Id) }
        guard !nodes.isEmpty && nodes.count <= limit else { return }
        let available=model.settings.Nodes
        savePicks()
        search=""
        onlyPicked=true
        model.nodeTesting=true
        results=Dictionary(uniqueKeysWithValues:nodes.map { ($0.Id,.init(State:"pending",Text:"等待检测")) })
        message="已完成 0 / \(nodes.count)"
        let running=Task {
            defer { model.nodeTesting=false; model.nodeTestTask=nil; task=nil }
            var completed=0
            do {
                try await model.nodeProbe.runClaude(nodes,available) { id,result in
                    results[id]=result
                    if result.State != "running" { completed += 1 }
                    message="已完成 \(completed) / \(nodes.count)"
                }
                message="检测完成 · \(results.values.filter(\.reachable).count) 个节点 API 可达"
            } catch {
                let cancelled=Task.isCancelled
                for node in nodes where ["pending","running"].contains(results[node.Id]?.State ?? "") {
                    results[node.Id] = .init(State:cancelled ? "cancelled" : "failed",Text:cancelled ? "已取消" : "API 连接失败")
                }
                message=cancelled ? "检测已取消 · 已完成 \(completed) / \(nodes.count)" : "专项检测未完成，可重新检测。"
            }
        }
        task=running
        model.nodeTestTask=running
    }
}

struct StorageView: View {
    private struct Snapshot: Decodable {
        let Temporary: Int64
        let BrowserProfiles: Int64
        let Kernel: Int64
        let KernelPresent: Bool
        let KernelDirectory: String?
    }
    private struct Cleanup: Decodable { let Removed: Int }

    @ObservedObject var model: AppState
    @Environment(\.dismiss) private var dismiss
    @State private var data: Snapshot?
    @State private var busy=false
    @State private var confirmRemoval=false
    @State private var message=""

    init(model: AppState) {
        self.model=model
        if model.previewMode && model.previewStorageUsed {
            _data=State(initialValue:Snapshot(Temporary:318_000,BrowserProfiles:320_000_000,
                Kernel:2_570_000_000,KernelPresent:true,KernelDirectory:nil))
            _message=State(initialValue:"界面示例")
            _confirmRemoval=State(initialValue:model.previewStorageConfirmation)
        }
    }

    var body: some View {
        VStack(alignment:.leading,spacing:12) {
            Text("存储管理").font(.system(size:22,weight:.semibold))
            Text("查看 Claude Link 管理的文件大小。").foregroundStyle(Palette.color("Muted"))
            Card {
                LabeledContent("临时文件",value:size(data?.Temporary))
                Text("清理超过一小时的闲置检测文件，以及未完成的内核操作留下的文件。").foregroundStyle(Palette.color("Muted"))
                Button("清理闲置文件") { run(clean:true) }.disabled(busy || (data?.Temporary ?? 0) == 0)
                Divider()
                LabeledContent("独立浏览器数据",value:size(data?.BrowserProfiles))
                Text("包括登录状态、书签和网站数据。").foregroundStyle(Palette.color("Muted"))
                Divider()
                LabeledContent("可选指纹内核",value:data?.KernelPresent == false ? "未安装" : size(data?.Kernel))
                Text("卸载后，已保存的独立浏览器环境可在重新下载内核后继续使用。").foregroundStyle(Palette.color("Muted"))
                if confirmRemoval {
                    VStack(alignment:.leading,spacing:8) {
                        Text("确认卸载指纹内核？").fontWeight(.semibold)
                        Text("卸载后需要重新下载内核。已保存的登录、书签和网站数据会保留。")
                        HStack {
                            Button("取消") { confirmRemoval=false }
                            Button("卸载内核",role:.destructive) {
                                confirmRemoval=false
                                run(removeKernel:true)
                            }
                        }
                    }.padding(12).frame(maxWidth:.infinity,alignment:.leading)
                        .background(Palette.color("WarningBg"),in:RoundedRectangle(cornerRadius:8))
                } else {
                    Button("卸载指纹内核",role:.destructive) { confirmRemoval=true }.disabled(busy || data?.KernelPresent != true)
                }
            }
            Text(message.isEmpty ? " " : message).foregroundStyle(Palette.color("Muted"))
            HStack {
                Spacer()
                Button("刷新") { run() }.disabled(busy)
                Button("关闭") { dismiss() }.keyboardShortcut(.cancelAction).disabled(busy)
            }
        }
        .padding(24).frame(width:510).background(Palette.color("Surface"))
        .interactiveDismissDisabled(busy)
        .onAppear { if !(model.previewMode && model.previewStorageUsed) { run() } }
    }

    private func size(_ bytes: Int64?) -> String {
        guard let bytes else { return "…" }
        if bytes == 0 { return "0 B" }
        return ByteCountFormatter.string(fromByteCount:bytes,countStyle:.decimal)
    }

    private func run(clean: Bool=false, removeKernel: Bool=false) {
        guard !busy && !model.browserEnvironmentBusy else { return }
        busy=true
        model.browserEnvironmentBusy=true
        message=clean ? "正在检查闲置文件…" : removeKernel ? "正在卸载指纹内核…" : "正在计算占用…"
        let root=AppPaths.root
        Task {
            defer { model.browserEnvironmentBusy=false; busy=false }
            do {
                var status=""
                if clean {
                    let response=try await Bridge.call(["operation":"clean-browser-staging","root":root.path])
                    let staging=try JSONDecoder().decode(Cleanup.self,from:response).Removed
                    let removed=await Task.detached { TemporaryData.sweepBrowsers(root,includeLatency:true) }.value + staging
                    status=removed > 0 ? "已清理 \(removed) 个临时目录。" : "当前没有可清理的闲置文件。"
                }
                if removeKernel, let directory=data?.KernelDirectory {
                    guard let idle=await Task.detached(operation:{ TemporaryData.isKernelIdle(directory) }).value else {
                        throw ClientError.message("暂时无法确认浏览器状态，请稍后重试。")
                    }
                    guard idle else { throw ClientError.message("请用 ⌘Q 退出独立指纹浏览器后再卸载。") }
                    _=try await Bridge.call(["operation":"remove-browser-kernel","root":root.path])
                    model.fingerprintStatus=try? await FingerprintBrowser.status()
                    status="指纹内核已卸载。"
                }
                let bytes=await Task.detached { TemporaryData.inspectBytes(root) }.value
                let reply=try await Bridge.call(["operation":"storage-usage","root":root.path,"temporary":bytes])
                data=try JSONDecoder().decode(Snapshot.self,from:reply)
                message=status
            } catch { message=error.localizedDescription }
        }
    }
}
