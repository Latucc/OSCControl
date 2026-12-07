import struct, sys, os, re

path = sys.argv[1]
size = os.path.getsize(path)
print(f"File: {path}\nSize: {size} bytes ({size/1024/1024:.1f} MB)")

f = open(path, 'rb')
data_head = f.read(0x1000)
if data_head[:2] != b'MZ':
    print("Not MZ")
    sys.exit()
pe_off = struct.unpack_from('<I', data_head, 0x3c)[0]
f.seek(pe_off)
pe = f.read(0x200)
print("PE offset:", hex(pe_off), "sig:", pe[:4])
machine, nsec = struct.unpack_from('<HH', pe, 4)
print("Machine:", hex(machine), "Sections:", nsec)
opt_size = struct.unpack_from('<H', pe, 20)[0]
subsystem = struct.unpack_from('<H', pe, 24+68)[0]
print("Subsystem:", subsystem)
sec_table = pe_off + 24 + opt_size
f.seek(sec_table)
sects = []
for i in range(nsec):
    s = f.read(40)
    name = s[:8].rstrip(b'\0').decode('latin1')
    vsize, vaddr, rawsize, rawptr = struct.unpack_from('<IIII', s, 8)
    print(f"  {name:8s} vaddr={vaddr:#x} vsize={vsize:#x} raw={rawptr:#x} rawsize={rawsize:#x}")
    sects.append((name, rawptr, rawsize))

# scan for archive magic
magics = {
    b'7z\xbc\xaf\x27\x1c': '7z',
    b'PK\x03\x04': 'zip',
    b'Rar!\x1a\x07': 'rar',
    b'MSCF\x00\x00\x00\x00': 'cab',
    b'\x1f\x8b\x08': 'gzip',
    b'BZh': 'bzip2',
    b'\xfd7zXZ\x00': 'xz',
    b'ISc(': 'installshield',
    b'Nullsoft': 'nsis',
    b'MZ': 'MZ',
}
f.seek(0)
# stream scan
chunk_size = 4*1024*1024
prev = b''
offset = 0
hits = {}
while True:
    chunk = f.read(chunk_size)
    if not chunk:
        break
    buf = prev + chunk
    base = offset - len(prev)
    for magic, name in magics.items():
        start = 0
        while True:
            idx = buf.find(magic, start)
            if idx < 0: break
            abspos = base + idx
            hits.setdefault(name, []).append(abspos)
            start = idx + 1
    prev = chunk[-64:]
    offset += len(chunk)

for name, positions in hits.items():
    print(f"\n{name}: {len(positions)} hits")
    for p in positions[:20]:
        print(f"   {p:#x}")
