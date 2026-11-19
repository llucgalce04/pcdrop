import Darwin
import Foundation

enum LocalNetwork {
    /// Every other IPv4 address on the phone's Wi‑Fi subnet, at most the /24 around the phone.
    static func wifiSubnetHosts() -> [String] {
        var list: UnsafeMutablePointer<ifaddrs>?
        guard getifaddrs(&list) == 0, let first = list else { return [] }
        defer { freeifaddrs(list) }

        for pointer in sequence(first: first, next: { $0.pointee.ifa_next }) {
            let entry = pointer.pointee
            guard let address = entry.ifa_addr, let netmask = entry.ifa_netmask,
                  address.pointee.sa_family == UInt8(AF_INET),
                  String(cString: entry.ifa_name) == "en0",
                  entry.ifa_flags & UInt32(IFF_UP) != 0 else { continue }

            let ip = ipv4(address)
            var mask = ipv4(netmask)
            if mask < 0xFFFF_FF00 { mask = 0xFFFF_FF00 } // never probe more than 254 hosts
            let network = ip & mask
            let broadcast = network | ~mask
            guard broadcast > network + 1 else { return [] }
            return (network + 1 ..< broadcast).filter { $0 != ip }.map { format($0) }
        }
        return []
    }

    private static func ipv4(_ pointer: UnsafeMutablePointer<sockaddr>) -> UInt32 {
        pointer.withMemoryRebound(to: sockaddr_in.self, capacity: 1) {
            UInt32(bigEndian: $0.pointee.sin_addr.s_addr)
        }
    }

    private static func format(_ value: UInt32) -> String {
        "\(value >> 24 & 0xFF).\(value >> 16 & 0xFF).\(value >> 8 & 0xFF).\(value & 0xFF)"
    }
}
