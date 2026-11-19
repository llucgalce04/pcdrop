import SwiftUI

/// The round "device" bubble, AirDrop style: gradient circle, progress ring, check when done.
struct PCAvatar: View {
    var progress: Double? = nil
    var done: Bool = false
    var dimmed: Bool = false
    var size: CGFloat = 92

    private var gradient: LinearGradient {
        LinearGradient(colors: [Color(red: 0.13, green: 0.41, blue: 0.93), Color(red: 0.0, green: 0.78, blue: 1.0)],
                       startPoint: .topLeading, endPoint: .bottomTrailing)
    }

    var body: some View {
        ZStack {
            Circle()
                .fill(done ? AnyShapeStyle(Color.green) : AnyShapeStyle(gradient))
                .frame(width: size, height: size)
                .opacity(dimmed ? 0.35 : 1)
                .shadow(color: .black.opacity(0.12), radius: 8, y: 4)

            Image(systemName: done ? "checkmark" : "desktopcomputer")
                .font(.system(size: size * 0.4, weight: done ? .bold : .medium))
                .foregroundColor(.white)

            if let progress {
                Circle()
                    .stroke(Color.primary.opacity(0.1), lineWidth: 4)
                    .frame(width: size + 14, height: size + 14)
                Circle()
                    .trim(from: 0, to: CGFloat(progress))
                    .stroke(done ? Color.green : Color.accentColor,
                            style: StrokeStyle(lineWidth: 4, lineCap: .round))
                    .rotationEffect(.degrees(-90))
                    .frame(width: size + 14, height: size + 14)
                    .animation(.linear(duration: 0.2), value: progress)
            }
        }
        .frame(width: size + 24, height: size + 24)
        .animation(.spring(response: 0.35, dampingFraction: 0.7), value: done)
    }
}

/// Expanding rings while we look for the PC.
struct RadarPulse: View {
    var size: CGFloat = 92
    @State private var animate = false

    var body: some View {
        ZStack {
            ForEach(0..<3, id: \.self) { i in
                Circle()
                    .stroke(Color.accentColor.opacity(0.45), lineWidth: 2)
                    .frame(width: size, height: size)
                    .scaleEffect(animate ? 2.1 : 1)
                    .opacity(animate ? 0 : 0.9)
                    .animation(.easeOut(duration: 2.1).repeatForever(autoreverses: false).delay(Double(i) * 0.7),
                               value: animate)
            }
        }
        .onAppear { animate = true }
    }
}
