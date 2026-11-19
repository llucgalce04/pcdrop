import SwiftUI

struct ContentView: View {
    private enum Status {
        case checking
        case found(FoundPC)
        case notFound
    }

    @State private var status: Status = .checking

    var body: some View {
        ScrollView {
            VStack(spacing: 28) {
                VStack(spacing: 12) {
                    ZStack {
                        if isChecking {
                            RadarPulse(size: 110)
                        }
                        PCAvatar(dimmed: !isFound, size: 110)
                    }
                    .padding(.top, 36)

                    Text(title)
                        .font(.title2.bold())
                    Text(subtitle)
                        .font(.subheadline)
                        .foregroundColor(.secondary)
                        .multilineTextAlignment(.center)
                        .fixedSize(horizontal: false, vertical: true)

                    Button {
                        Task { await check() }
                    } label: {
                        Label("Probar conexión", systemImage: "arrow.clockwise")
                    }
                    .buttonStyle(.borderedProminent)
                    .disabled(isChecking)
                    .padding(.top, 6)
                }
                .padding(.horizontal, 8)

                VStack(alignment: .leading, spacing: 14) {
                    Text("Cómo enviar")
                        .font(.headline)
                    StepRow(number: 1, text: "Abre una foto, un vídeo, un archivo o una web.")
                    StepRow(number: 2, text: "Toca Compartir.")
                    StepRow(number: 3, text: "Elige PC Drop en la fila de apps y toca tu PC.")
                    StepRow(number: 4, text: "Solo la primera vez: en el PC sale un aviso con un código. Si coincide con el del iPhone, dale a Permitir.")
                    Text("¿No aparece? Desliza la fila de apps hasta el final, toca «Más» y añade PC Drop a favoritos para tenerlo siempre a mano.")
                        .font(.footnote)
                        .foregroundColor(.secondary)
                        .fixedSize(horizontal: false, vertical: true)
                }
                .padding(18)
                .frame(maxWidth: .infinity, alignment: .leading)
                .background(
                    RoundedRectangle(cornerRadius: 16, style: .continuous)
                        .fill(Color(UIColor.secondarySystemGroupedBackground))
                )
            }
            .padding(20)
        }
        .background(Color(UIColor.systemGroupedBackground).ignoresSafeArea())
        .task { await check() }
    }

    private var isChecking: Bool {
        if case .checking = status { return true }
        return false
    }

    private var isFound: Bool {
        if case .found = status { return true }
        return false
    }

    private var title: String {
        switch status {
        case .checking: return "Buscando tu PC…"
        case .found(let pc): return pc.name
        case .notFound: return "PC no encontrado"
        }
    }

    private var subtitle: String {
        switch status {
        case .checking:
            return " "
        case .found(let pc):
            return "Encontrado por \(pc.route). La primera vez que le envíes algo, acepta el emparejamiento en el PC."
        case .notFound:
            return "No encuentro ningún PC con PC Drop. Conéctate a la misma Wi‑Fi que el PC y revisa que esté permitido Ajustes › PC Drop › Red local."
        }
    }

    @MainActor
    private func check() async {
        withAnimation { status = .checking }
        let found = await PCClient.shared.discover()
        withAnimation(.spring()) {
            if let found {
                status = .found(found)
            } else {
                status = .notFound
            }
        }
    }
}

private struct StepRow: View {
    let number: Int
    let text: String

    var body: some View {
        HStack(alignment: .top, spacing: 12) {
            Text("\(number)")
                .font(.subheadline.bold())
                .foregroundColor(.white)
                .frame(width: 26, height: 26)
                .background(Circle().fill(Color.accentColor))
            Text(text)
                .font(.subheadline)
                .fixedSize(horizontal: false, vertical: true)
            Spacer(minLength: 0)
        }
    }
}
