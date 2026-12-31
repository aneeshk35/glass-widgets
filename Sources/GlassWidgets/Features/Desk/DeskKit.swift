import CoreAudio
import SwiftUI

// Pieces the Desk widgets share.

/// "‹ 2 of 8 ›", for lists longer than the widget.
struct DeskPager: View {
    @Binding var page: Int
    let pages: Int

    var body: some View {
        if pages > 1 {
            HStack(spacing: 0) {
                IconButton("chevron.left", "Newer", size: 9) { page = max(0, page - 1) }.opacity(page > 0 ? 1 : 0.3).disabled(page == 0)
                Text("\(min(page, pages - 1) + 1) of \(pages)").font(G.number(10, weight: .medium)).foregroundStyle(G.secondary)
                IconButton("chevron.right", "Older", size: 9) { page = min(pages - 1, page + 1) }
                    .opacity(page < pages - 1 ? 1 : 0.3).disabled(page >= pages - 1)
            }
            .fixedSize()
        }
    }

    static func pages(_ count: Int, per size: Int) -> Int { max(1, (count + size - 1) / size) }

    static func slice<T>(_ items: [T], page: Int, per size: Int) -> [T] {
        let start = min(max(page, 0), pages(items.count, per: size) - 1) * size
        return Array(items.dropFirst(start).prefix(size))
    }
}

/// Small explanation under a setting in an options panel.
struct DeskNote: View {
    let text: String
    init(_ text: String) { self.text = text }
    var body: some View {
        Text(text).font(.system(size: 11.5)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
    }
}

/// Reading and writing CoreAudio properties. None of this needs microphone permission. Any thread.
enum DeskAudio {
    static let system = AudioObjectID(kAudioObjectSystemObject)

    static func address(_ selector: AudioObjectPropertySelector, _ scope: AudioObjectPropertyScope = kAudioObjectPropertyScopeGlobal) -> AudioObjectPropertyAddress {
        AudioObjectPropertyAddress(mSelector: selector, mScope: scope, mElement: kAudioObjectPropertyElementMain)
    }

    static func objects(_ object: AudioObjectID, _ selector: AudioObjectPropertySelector, _ scope: AudioObjectPropertyScope = kAudioObjectPropertyScopeGlobal) -> [AudioObjectID] {
        var a = address(selector, scope), size: UInt32 = 0
        guard AudioObjectGetPropertyDataSize(object, &a, 0, nil, &size) == noErr, size > 0 else { return [] }
        var ids = [AudioObjectID](repeating: 0, count: Int(size) / MemoryLayout<AudioObjectID>.size)
        guard AudioObjectGetPropertyData(object, &a, 0, nil, &size, &ids) == noErr else { return [] }
        // The list can shrink between the two calls.
        return Array(ids.prefix(Int(size) / MemoryLayout<AudioObjectID>.size)).filter { $0 != kAudioObjectUnknown }
    }

    static func value<T: Numeric & BitwiseCopyable>(_ object: AudioObjectID, _ selector: AudioObjectPropertySelector, _ scope: AudioObjectPropertyScope = kAudioObjectPropertyScopeGlobal, as type: T.Type = T.self) -> T? {
        var a = address(selector, scope), v = T.zero, size = UInt32(MemoryLayout<T>.size)
        guard AudioObjectGetPropertyData(object, &a, 0, nil, &size, &v) == noErr else { return nil }
        return v
    }

    static func flag(_ object: AudioObjectID, _ selector: AudioObjectPropertySelector, _ scope: AudioObjectPropertyScope = kAudioObjectPropertyScopeGlobal) -> Bool? {
        value(object, selector, scope, as: UInt32.self).map { $0 != 0 }
    }

    static func text(_ object: AudioObjectID, _ selector: AudioObjectPropertySelector) -> String? {
        var a = address(selector), size = UInt32(MemoryLayout<Unmanaged<CFString>?>.size)
        var s: Unmanaged<CFString>?
        guard AudioObjectGetPropertyData(object, &a, 0, nil, &size, &s) == noErr, let s else { return nil }
        let text = s.takeRetainedValue() as String
        return text.isEmpty ? nil : text
    }

    static func canSet(_ object: AudioObjectID, _ selector: AudioObjectPropertySelector, _ scope: AudioObjectPropertyScope) -> Bool {
        var a = address(selector, scope), ok = DarwinBoolean(false)
        return AudioObjectHasProperty(object, &a) && AudioObjectIsPropertySettable(object, &a, &ok) == noErr && ok.boolValue
    }

    @discardableResult
    static func set<T: Numeric & BitwiseCopyable>(_ object: AudioObjectID, _ selector: AudioObjectPropertySelector, _ scope: AudioObjectPropertyScope = kAudioObjectPropertyScopeGlobal, to value: T) -> Bool {
        var a = address(selector, scope), v = value
        return AudioObjectSetPropertyData(object, &a, 0, nil, UInt32(MemoryLayout<T>.size), &v) == noErr
    }
}

/// Holds a system listener's callback. The system may still be calling it as it's removed, so it's
/// let go a little later.
final class DeskCallback {
    let fire: () -> Void
    init(_ fire: @escaping () -> Void) { self.fire = fire }

    func retained() -> UnsafeMutableRawPointer { Unmanaged.passRetained(self).toOpaque() }

    static func call(_ pointer: UnsafeMutableRawPointer?) {
        guard let pointer else { return }
        Unmanaged<DeskCallback>.fromOpaque(pointer).takeUnretainedValue().fire()
    }

    static func releaseLater(_ pointer: UnsafeMutableRawPointer) {
        let address = UInt(bitPattern: pointer)
        DispatchQueue.global(qos: .utility).asyncAfter(deadline: .now() + 5) {
            guard let p = UnsafeMutableRawPointer(bitPattern: address) else { return }
            Unmanaged<DeskCallback>.fromOpaque(p).release()
        }
    }
}

private let deskAudioChanged: AudioObjectPropertyListenerProc = { _, _, _, pointer in
    DeskCallback.call(pointer)
    return noErr
}

/// Calls `changed` (on a system thread) whenever one CoreAudio property changes, until it's released.
/// This uses the C callback because block listeners added from Swift can't be removed again.
final class DeskAudioListener {
    private let object: AudioObjectID
    private var address: AudioObjectPropertyAddress
    private let pointer: UnsafeMutableRawPointer

    init?(_ object: AudioObjectID, _ selector: AudioObjectPropertySelector, _ scope: AudioObjectPropertyScope = kAudioObjectPropertyScopeGlobal, changed: @escaping () -> Void) {
        self.object = object
        address = DeskAudio.address(selector, scope)
        pointer = DeskCallback(changed).retained()
        if !AudioObjectHasProperty(object, &address) || AudioObjectAddPropertyListener(object, &address, deskAudioChanged, pointer) != noErr {
            DeskCallback.releaseLater(pointer)
            added = false
            return nil
        }
    }

    private var added = true

    deinit {
        guard added else { return }
        AudioObjectRemovePropertyListener(object, &address, deskAudioChanged, pointer)
        DeskCallback.releaseLater(pointer)
    }
}
