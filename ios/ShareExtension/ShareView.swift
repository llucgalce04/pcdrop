import SwiftUI

struct ShareView: View {
    @ObservedObject var model: ShareModel

    var body: some View {
        VStack(spacing: 0) {
            header
            Divider()
            Spacer(minLength: 24)
            device
            Spacer(minLength: 24)
        }
        .background(Color(UIColor.systemGroupedBackground).ignoresSafeArea())
    }

    private var header: some View {
        HStack(spacing: 12) {
            Thumbnail(image: model.thumbnail, symbol: model.symbol)
            VStack(alignment: .leading, spacing: 2) {
                Text(model.summary)
                    .font(.headline)
                    .lineLimit(1)
                Text("PC Drop")
                    .font(.subheadline)
                    .foregroundColor(.secondary)
            }
            Spacer()
            Button(action: model.cancel) {
                Image(systemName: "xmark")
                    .font(.system(size: 13, weight: .bold))
                    .foregroundColor(.secondary)
                    .frame(width: 30, height: 30)
                    .background(Circle().fill(Color(UIColor.tertiarySystemFill)))
            }
            .accessibilityLabel("Cancelar")
        }
        .padding(16)
    }

    private var device: some View {
        VStack(spacing: 12) {
            ZStack {
                if model.isBusy {
                    RadarPulse()
                }
                Button(action: model.tap) {
                    PCAvatar(progress: showsRing ? model.progress : nil,
                             done: model.phase == .done,
                             dimmed: model.pc == nil)
                }
                .buttonStyle(.plain)
                .disabled(!model.canTap)
            }
            Text(model.pc?.name ?? "Tu PC")
                .font(.headline)
            if let code = model.pairingCode {
                Text(code)
                    .font(.system(size: 40, weight: .bold, design: .rounded))
                    .monospacedDigit()
                    .kerning(6)
                    .padding(.vertical, 4)
            }
            Text(model.statusText)
                .font(.subheadline)
                .foregroundColor(model.isError ? .red : .secondary)
                .multilineTextAlignment(.center)
                .fixedSize(horizontal: false, vertical: true)
            if model.isError {
                Button("Reintentar", action: model.retry)
                    .buttonStyle(.bordered)
                    .padding(.top, 4)
            }
        }
        .padding(.horizontal, 32)
    }

    private var showsRing: Bool {
        model.phase == .sending || model.phase == .done
    }
}

private struct Thumbnail: View {
    let image: UIImage?
    let symbol: String

    var body: some View {
        ZStack {
            if let image {
                Image(uiImage: image)
                    .resizable()
                    .scaledToFill()
            } else {
                Color(UIColor.secondarySystemFill)
                Image(systemName: symbol)
                    .font(.system(size: 22, weight: .medium))
                    .foregroundColor(.accentColor)
            }
        }
        .frame(width: 52, height: 52)
        .clipShape(RoundedRectangle(cornerRadius: 10, style: .continuous))
    }
}
