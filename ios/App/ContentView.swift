import SwiftUI

struct ContentView: View {
    @StateObject private var model = AppModel()
    @Environment(\.scenePhase) private var scenePhase
    @State private var askAddress = false
    @State private var address = ""

    var body: some View {
        ScrollView {
            VStack(spacing: 22) {
                device
                inbox
                alerts
                howTo
            }
            .padding(20)
        }
        .background(Color(UIColor.systemGroupedBackground).ignoresSafeArea())
        .onAppear { model.activate() }
        .alert("Dirección del PC", isPresented: $askAddress) {
            TextField("100.x.y.z", text: $address)
                .keyboardType(.numbersAndPunctuation)
                .textInputAutocapitalization(.never)
                .autocorrectionDisabled()
            Button("Buscar") { model.useAddress(address) }
            Button("Cancelar", role: .cancel) {}
        } message: {
            Text("Su IP de Tailscale (o la de casa). En el PC la ves en el icono de Tailscale de la barra de tareas.")
        }
        .onChange(of: scenePhase) { phase in
            if phase == .active {
                model.activate()
            } else if phase == .background {
                model.deactivate()
            }
        }
    }

    // MARK: - PC

    private var device: some View {
        VStack(spacing: 12) {
            ZStack {
                if model.isBusy {
                    RadarPulse(size: 110)
                }
                PCAvatar(progress: model.ringProgress, dimmed: model.pc == nil, size: 110)
            }
            .padding(.top, 28)

            Text(model.title)
                .font(.title2.bold())
            if let code = model.pairingCode {
                Text(code)
                    .font(.system(size: 40, weight: .bold, design: .rounded))
                    .monospacedDigit()
                    .kerning(6)
            }
            Text(model.subtitle)
                .font(.subheadline)
                .foregroundColor(.secondary)
                .multilineTextAlignment(.center)
                .fixedSize(horizontal: false, vertical: true)
            action
                .padding(.top, 4)
        }
        .padding(.horizontal, 8)
    }

    @ViewBuilder private var action: some View {
        switch model.status {
        case .unpaired:
            Button(action: model.pair) {
                Label("Emparejar este iPhone", systemImage: "link")
            }
            .buttonStyle(.borderedProminent)
        case .notFound, .failed:
            VStack(spacing: 12) {
                Button(action: model.refresh) {
                    Label("Reintentar", systemImage: "arrow.clockwise")
                }
                .buttonStyle(.bordered)
                Button {
                    address = ""
                    askAddress = true
                } label: {
                    Label("Escribir dirección del PC", systemImage: "keyboard")
                        .font(.subheadline)
                }
            }
        default:
            EmptyView()
        }
    }

    // MARK: - What arrived from the PC

    @ViewBuilder private var inbox: some View {
        switch model.inbox {
        case .idle:
            EmptyView()
        case .receiving(let index, let total, let fraction):
            Panel {
                VStack(alignment: .leading, spacing: 10) {
                    Label(total > 1 ? "Recibiendo \(index + 1) de \(total)…" : "Recibiendo del PC…",
                          systemImage: "arrow.down.circle")
                        .font(.headline)
                    ProgressView(value: fraction)
                }
            }
        case .saved(let photos, let files, let copied):
            Panel {
                VStack(alignment: .leading, spacing: 12) {
                    if let copied = copied {
                        Label("Copiado en el portapapeles", systemImage: "doc.on.clipboard.fill")
                            .font(.headline)
                            .foregroundColor(.green)
                        Text(copied.trimmingCharacters(in: .whitespacesAndNewlines))
                            .font(.subheadline)
                            .foregroundColor(.secondary)
                            .lineLimit(4)
                            .fixedSize(horizontal: false, vertical: true)
                        if let url = model.link(in: copied) {
                            Button {
                                model.open(url)
                            } label: {
                                Label("Abrir enlace", systemImage: "safari")
                            }
                            .buttonStyle(.bordered)
                        }
                    }
                    if photos + files > 0 || copied == nil {
                        Label(savedText(photos: photos, files: files), systemImage: "checkmark.circle.fill")
                            .font(.headline)
                            .foregroundColor(photos + files > 0 ? .green : .red)
                    }
                    HStack(spacing: 10) {
                        if photos > 0 {
                            Button(action: model.openPhotos) {
                                Label("Abrir Fotos", systemImage: "photo.on.rectangle")
                            }
                            .buttonStyle(.bordered)
                        }
                        if files > 0 {
                            Button(action: model.openFiles) {
                                Label("Ver en Archivos", systemImage: "folder")
                            }
                            .buttonStyle(.bordered)
                        }
                    }
                }
            }
        case .failed(let message):
            Panel {
                Label(message, systemImage: "exclamationmark.triangle.fill")
                    .font(.headline)
                    .foregroundColor(.red)
            }
        }
    }

    // MARK: - Notifications

    @ViewBuilder private var alerts: some View {
        if model.status == .ready {
            Panel {
                VStack(alignment: .leading, spacing: 12) {
                    if model.notifyOn {
                        Label("Avisos activados", systemImage: "bell.badge.fill")
                            .font(.headline)
                            .foregroundColor(.green)
                        Text("Cuando el PC te envíe algo te llegará un aviso, aunque la app esté cerrada. Tócalo y se abre PC Drop para recibirlo.")
                            .font(.subheadline)
                            .foregroundColor(.secondary)
                            .fixedSize(horizontal: false, vertical: true)
                        Button(role: .destructive, action: model.disableNotifications) {
                            Text("Desactivar avisos")
                                .font(.subheadline)
                        }
                        .disabled(model.notifyBusy)
                    } else {
                        Label("Avisos cuando el PC te envíe algo", systemImage: "bell")
                            .font(.headline)
                        Text("iOS solo deja que esta app avise a través de otra app gratuita: Bark.")
                            .font(.subheadline)
                            .foregroundColor(.secondary)
                            .fixedSize(horizontal: false, vertical: true)
                        StepRow(number: 1, text: "Instala Bark, ábrela y permite sus notificaciones.")
                        StepRow(number: 2, text: "En Bark, copia tu dirección: la que empieza por https://api.day.app/")
                        StepRow(number: 3, text: "Vuelve aquí y toca Pegar. Te llegará un aviso de prueba.")
                        HStack(spacing: 10) {
                            Button(action: model.openBark) {
                                Label(model.barkInstalled ? "Abrir Bark" : "Instalar Bark",
                                      systemImage: model.barkInstalled ? "arrow.up.forward.app" : "arrow.down.app")
                            }
                            .buttonStyle(.bordered)
                            Button(action: model.pasteBarkAddress) {
                                Label("Pegar", systemImage: "doc.on.clipboard")
                            }
                            .buttonStyle(.borderedProminent)
                            .disabled(model.notifyBusy)
                            if model.notifyBusy {
                                ProgressView()
                            }
                        }
                    }
                    if let message = model.notifyMessage {
                        Text(message)
                            .font(.footnote)
                            .foregroundColor(.red)
                            .fixedSize(horizontal: false, vertical: true)
                    }
                }
            }
        }
    }

    private func savedText(photos: Int, files: Int) -> String {
        var parts: [String] = []
        if photos > 0 { parts.append(photos == 1 ? "1 guardado en Fotos" : "\(photos) guardados en Fotos") }
        if files > 0 { parts.append(files == 1 ? "1 en Archivos" : "\(files) en Archivos") }
        return parts.isEmpty ? "No se pudo guardar nada" : parts.joined(separator: " · ")
    }

    // MARK: - How to

    private var howTo: some View {
        Panel {
            VStack(alignment: .leading, spacing: 14) {
                Text("Del iPhone al PC")
                    .font(.headline)
                StepRow(number: 1, text: "En una foto, vídeo, archivo o web, toca Compartir.")
                StepRow(number: 2, text: "Elige PC Drop y toca tu PC.")
                Divider().padding(.vertical, 2)
                Text("Del PC al iPhone")
                    .font(.headline)
                StepRow(number: 1, text: "En el PC: icono de PC Drop junto al reloj › Enviar al iPhone…, o clic derecho en un archivo › Enviar a › iPhone (PC Drop).")
                StepRow(number: 2, text: "¿Algo copiado en el PC? Pulsa Ctrl+Alt+C: el texto y los enlaces llegan al portapapeles del iPhone y las imágenes a Fotos.")
                StepRow(number: 3, text: "Abre esta app (o toca el aviso): se recibe solo. Fotos y vídeos van a Fotos; el resto a Archivos › En mi iPhone › PC Drop.")
                Text("La primera vez, tanto aquí como en Compartir, el PC te pedirá permitir el emparejamiento con un código.")
                    .font(.footnote)
                    .foregroundColor(.secondary)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
    }
}

private struct Panel<Content: View>: View {
    @ViewBuilder let content: Content

    var body: some View {
        content
            .padding(18)
            .frame(maxWidth: .infinity, alignment: .leading)
            .background(
                RoundedRectangle(cornerRadius: 16, style: .continuous)
                    .fill(Color(UIColor.secondarySystemGroupedBackground))
            )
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
