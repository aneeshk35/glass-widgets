import AppKit
import SwiftUI

struct NowPlayingWidget: View {
    @ObservedObject private var media = Services.shared.media

    var body: some View {
        if let track = media.track {
            HStack(spacing: 14) {
                artwork
                VStack(alignment: .leading, spacing: 4) {
                    WidgetLabel(media.app?.name ?? "Now playing", "music.note")
                    Spacer(minLength: 0)
                    Text(track.title).font(.system(size: 14, weight: .semibold)).lineLimit(1)
                    Text(track.artist).font(G.body).foregroundStyle(G.secondary).lineLimit(1)
                    Spacer(minLength: 0)
                    TimelineView(.periodic(from: .now, by: 1)) { _ in
                        let pos = track.livePosition
                        VStack(spacing: 3) {
                            MeterBar(value: track.duration > 0 ? pos / track.duration : 0, height: 3)
                            HStack {
                                Text(Format.clock(pos))
                                Spacer()
                                Text("-" + Format.clock(track.duration - pos))
                            }
                            .font(G.number(9.5, weight: .medium))
                            .foregroundStyle(G.tertiary)
                        }
                    }
                    controls(playing: track.playing)
                }
            }
        } else {
            VStack(alignment: .leading, spacing: 0) {
                WidgetLabel("Now playing", "music.note")
                Spacer()
                HStack(spacing: 12) {
                    RoundedRectangle(cornerRadius: 10, style: .continuous).fill(G.chip)
                        .frame(width: 56, height: 56)
                        .overlay(Image(systemName: "music.note").foregroundStyle(G.tertiary))
                    VStack(alignment: .leading, spacing: 3) {
                        Text("Nothing playing").font(.system(size: 13, weight: .semibold))
                        EmptyHint(text: "Play something in Music or Spotify")
                    }
                }
                Spacer()
            }
        }
    }

    private var artwork: some View {
        Group {
            if let image = media.artwork {
                Image(nsImage: image).resizable().aspectRatio(contentMode: .fill)
            } else {
                LinearGradient(colors: [.white.opacity(0.35), .white.opacity(0.08)], startPoint: .topLeading, endPoint: .bottomTrailing)
                    .overlay(Image(systemName: "music.note").font(.system(size: 22)).foregroundStyle(G.secondary))
            }
        }
        .frame(width: 112, height: 112)
        .clipShape(RoundedRectangle(cornerRadius: 14, style: .continuous))
        .overlay(RoundedRectangle(cornerRadius: 14, style: .continuous).stroke(.white.opacity(0.12), lineWidth: 0.5))
    }

    private func controls(playing: Bool) -> some View {
        HStack(spacing: 22) {
            iconButton("backward.fill", size: 13) { media.previous() }
            iconButton(playing ? "pause.fill" : "play.fill", size: 17) { media.playPause() }
            iconButton("forward.fill", size: 13) { media.next() }
        }
        .frame(maxWidth: .infinity)
    }

    private func iconButton(_ symbol: String, size: CGFloat, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Image(systemName: symbol).font(.system(size: size, weight: .semibold)).frame(width: 26, height: 22).contentShape(Rectangle())
        }
        .buttonStyle(.plain)
    }
}

struct QuickCaptureWidget: View {
    @ObservedObject private var store = Services.shared.notes
    @State private var draft = ""
    @State private var copied: UUID?
    @FocusState private var focused: Bool

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            WidgetLabel("Quick capture", "square.and.pencil")
            TextField("", text: $draft, prompt: Text("Type a thought, press return").foregroundStyle(G.tertiary))
                .textFieldStyle(.plain)
                .font(.system(size: 13))
                .focused($focused)
                .onSubmit { store.add(draft); draft = "" }
                .padding(.vertical, 6)
                .overlay(alignment: .bottom) { Rectangle().fill(focused ? .white.opacity(0.4) : G.track).frame(height: 1) }
            if store.notes.isEmpty {
                EmptyHint(text: "Notes stay on this Mac. Click one to copy it.")
            }
            ForEach(store.notes.prefix(3)) { note in
                HStack(spacing: 8) {
                    Text(note.text).font(G.body).foregroundStyle(copied == note.id ? G.primary : G.secondary).lineLimit(1)
                    Spacer(minLength: 4)
                    if copied == note.id {
                        Text("Copied").font(G.caption).foregroundStyle(G.secondary)
                    }
                    Button { store.remove(note) } label: {
                        Image(systemName: "xmark").font(.system(size: 9, weight: .bold)).foregroundStyle(G.tertiary)
                            .frame(width: 16, height: 16).contentShape(Rectangle())
                    }
                    .buttonStyle(.plain)
                }
                .contentShape(Rectangle())
                .onTapGesture { copy(note) }
            }
            if store.notes.count > 3 {
                Text("+\(store.notes.count - 3) more").font(G.caption).foregroundStyle(G.tertiary)
            }
        }
    }

    private func copy(_ note: Note) {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(note.text, forType: .string)
        copied = note.id
        DispatchQueue.main.asyncAfter(deadline: .now() + 1.5) { if copied == note.id { copied = nil } }
    }
}
