"""Packs the manifest and icon into a Win32 .res file for the C# compiler."""
import struct, sys
manifest, ico, out = sys.argv[1:]

def res(kind, name, data):
    head = struct.pack('<HHHH', 0xFFFF, kind, 0xFFFF, name) + struct.pack('<IHHII', 0, 0x1030, 0, 0, 0)
    body = struct.pack('<II', len(data), len(head) + 8) + head + data
    return body + b'\0' * (-len(body) % 4)

data = open(ico, 'rb').read()
count = struct.unpack('<HHH', data[:6])[2]
blob = struct.pack('<IIHHHHIHHII', 0, 32, 0xFFFF, 0, 0xFFFF, 0, 0, 0, 0, 0, 0)
group = data[:6]
for i in range(count):
    entry = data[6 + 16 * i:22 + 16 * i]
    size, offset = struct.unpack('<II', entry[8:])
    blob += res(3, i + 1, data[offset:offset + size])
    group += entry[:12] + struct.pack('<H', i + 1)
blob += res(14, 1, group) + res(24, 1, open(manifest, 'rb').read())
open(out, 'wb').write(blob)
