import UIKit
import SwiftUI
import UniformTypeIdentifiers

final class ShareViewController:UIViewController {
    override func viewDidLoad() {
        super.viewDidLoad()
        preferredContentSize=CGSize(width:0,height:460)
        let service=TransferService.shared
        let initialRows=Set(service.rows.map(\.id))
        let controller=UIHostingController(rootView:NavigationStack {
            ContentView(service:service,shareMode:true)
                .onReceive(service.$rows) { [weak self] rows in
                    if let row=rows.first,!initialRows.contains(row.id),row.direction=="send",row.state=="已发送" {
                        DispatchQueue.main.asyncAfter(deadline:.now()+0.15) { service.stop();self?.extensionContext?.completeRequest(returningItems:nil) }
                    }
                }
                .toolbar { ToolbarItem(placement:.cancellationAction) { Button("完成") { [weak self] in
                    service.stop();self?.extensionContext?.completeRequest(returningItems:nil)
                } } }
        })
        addChild(controller);view.addSubview(controller.view);controller.view.translatesAutoresizingMaskIntoConstraints=false
        NSLayoutConstraint.activate([controller.view.leadingAnchor.constraint(equalTo:view.leadingAnchor),controller.view.trailingAnchor.constraint(equalTo:view.trailingAnchor),controller.view.topAnchor.constraint(equalTo:view.topAnchor),controller.view.bottomAnchor.constraint(equalTo:view.bottomAnchor)])
        controller.didMove(toParent:self)
        importItems(service)
    }
    private func importItems(_ service:TransferService) {
        let providers=(extensionContext?.inputItems as? [NSExtensionItem] ?? []).flatMap{$0.attachments ?? []}
        guard !providers.isEmpty else { service.error="没有可以发送的内容";return }
        let group=DispatchGroup()
        let root=service.root
        for provider in providers {
            if let mediaType=preferredMediaType(for:provider) {
                loadFile(provider:provider,typeIdentifier:mediaType,root:root,service:service,group:group)
            } else if provider.hasItemConformingToTypeIdentifier(UTType.fileURL.identifier) {
                loadFileURLItem(provider:provider,root:root,service:service,group:group)
            } else if let dataType=preferredNonTextFileType(for:provider) {
                loadFile(provider:provider,typeIdentifier:dataType,root:root,service:service,group:group)
            } else if provider.hasItemConformingToTypeIdentifier(UTType.url.identifier) {
                group.enter()
                provider.loadItem(forTypeIdentifier:UTType.url.identifier) { value,error in
                    DispatchQueue.main.async {
                        if let error { service.error="读取链接失败：\(error.localizedDescription)" }
                        else if let url=Self.extractURL(from:value) { service.text += (service.text.isEmpty ? "":"\n")+url.absoluteString }
                        else { service.error="无法读取分享的链接" }
                        group.leave()
                    }
                }
            } else if provider.canLoadObject(ofClass:NSString.self) {
                group.enter()
                _=provider.loadObject(ofClass:NSString.self) { value,error in
                    DispatchQueue.main.async {
                        if let error { service.error="读取文字失败：\(error.localizedDescription)" }
                        else if let text=value as? String { service.text += (service.text.isEmpty ? "":"\n")+text }
                        else { service.error="无法读取分享的文字" }
                        group.leave()
                    }
                }
            } else { service.error="不支持此分享内容";return }
        }
        group.notify(queue:.main) { if service.error==nil { service.start(portOverride:0,publishBonjour:false) } }
    }

    private func preferredMediaType(for provider:NSItemProvider) -> String? {
        if let movie=provider.registeredTypeIdentifiers.first(where:{ UTType($0)?.conforms(to:.movie) == true }) {
            return movie
        }
        if let image=provider.registeredTypeIdentifiers.first(where:{ UTType($0)?.conforms(to:.image) == true }) {
            return image
        }
        return nil
    }

    private func preferredNonTextFileType(for provider:NSItemProvider) -> String? {
        provider.registeredTypeIdentifiers.first { identifier in
            guard let ut=UTType(identifier) else { return false }
            return ut.conforms(to:.data) && !ut.conforms(to:.url) && !ut.conforms(to:.plainText)
        }
    }

    private func preferredConcreteFileType(for provider:NSItemProvider) -> String? {
        provider.registeredTypeIdentifiers.first { identifier in
            guard let ut=UTType(identifier) else { return false }
            return ut.conforms(to:.data) && !ut.conforms(to:.url)
        }
    }

    private func loadFileURLItem(provider:NSItemProvider,root:URL,service:TransferService,group:DispatchGroup) {
        let fallbackType=preferredConcreteFileType(for:provider)
        group.enter()
        provider.loadItem(forTypeIdentifier:UTType.fileURL.identifier) { value,error in
            if let fileURL=Self.extractURL(from:value),fileURL.isFileURL {
                do {
                    let copied=try Self.copyCoordinatedFile(fileURL,root:root)
                    DispatchQueue.main.async { service.attachments.append(copied);group.leave() }
                    return
                } catch {
                    if let fallbackType {
                        self.loadFileRepresentationFallback(provider:provider,typeIdentifier:fallbackType,root:root,service:service,group:group)
                        return
                    }
                    DispatchQueue.main.async { service.error="读取分享文件失败：\(error.localizedDescription)";group.leave() }
                    return
                }
            }
            if let fallbackType {
                self.loadFileRepresentationFallback(provider:provider,typeIdentifier:fallbackType,root:root,service:service,group:group)
                return
            }
            let message=error?.localizedDescription ?? "无法解析文件路径"
            DispatchQueue.main.async { service.error="读取分享文件失败：\(message)";group.leave() }
        }
    }

    private func loadFile(provider:NSItemProvider,typeIdentifier:String,root:URL,service:TransferService,group:DispatchGroup) {
        group.enter()
        loadFileRepresentationFallback(provider:provider,typeIdentifier:typeIdentifier,root:root,service:service,group:group)
    }

    private func loadFileRepresentationFallback(provider:NSItemProvider,typeIdentifier:String,root:URL,service:TransferService,group:DispatchGroup) {
        provider.loadFileRepresentation(forTypeIdentifier:typeIdentifier) { url,error in
            do {
                if let error { throw error }
                guard let url else { throw CocoaError(.fileReadUnknown) }
                let copied=try TransferService.copyToOutbox(url,root:root)
                DispatchQueue.main.async { service.attachments.append(copied);group.leave() }
            } catch {
                DispatchQueue.main.async { service.error="读取分享文件失败：\(error.localizedDescription)";group.leave() }
            }
        }
    }

    private nonisolated static func copyCoordinatedFile(_ fileURL:URL,root:URL) throws -> URL {
        let scoped=fileURL.startAccessingSecurityScopedResource()
        defer { if scoped { fileURL.stopAccessingSecurityScopedResource() } }
        var coordinatorError:NSError?
        var copyResult:Result<URL,Error>?
        let coordinator=NSFileCoordinator()
        coordinator.coordinate(readingItemAt:fileURL,options:[],error:&coordinatorError) { coordinatedURL in
            copyResult=Result { try TransferService.copyToOutbox(coordinatedURL,root:root) }
        }
        if let coordinatorError { throw coordinatorError }
        guard let copyResult else { throw CocoaError(.fileReadUnknown) }
        return try copyResult.get()
    }

    private nonisolated static func extractURL(from value:NSSecureCoding?) -> URL? {
        if let url=value as? URL { return url }
        if let nsurl=value as? NSURL { return nsurl as URL }
        if let str=value as? String { return URL(string:str) }
        if let data=value as? Data {
            if let direct=URL(dataRepresentation:data,relativeTo:nil),direct.scheme != nil {
                return direct
            }
            if let plist=try? PropertyListSerialization.propertyList(from:data,options:[],format:nil) as? [Any],
               let first=plist.first as? String,
               let parsed=URL(string:first) {
                return parsed
            }
        }
        return nil
    }
}
