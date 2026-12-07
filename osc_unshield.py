import struct, sys, os, zlib, hashlib

def u16(d, o): return struct.unpack_from('<H', d, o)[0]
def u32(d, o): return struct.unpack_from('<I', d, o)[0]
def u64(d, o): return struct.unpack_from('<Q', d, o)[0]

def utf16(d, o):
    e = o
    while u16(d, e) != 0:
        e += 2
    return d[o:e].decode('utf-16le')

def ror8(x, n): return ((x >> n) | (x << (8 - n))) & 0xff

def deobfuscate(buf):
    out = bytearray(len(buf))
    seed = 0
    for i, b in enumerate(buf):
        out[i] = (ror8(b ^ 0xd5, 2) - (seed % 0x47)) & 0xff
        seed += 1
    return bytes(out)

class Cab:
    def __init__(self, hdr_path):
        self.data = open(hdr_path, 'rb').read()
        sig, version, self.volinfo, self.caboff, cabsize = struct.unpack_from('<5I', self.data, 0)
        assert sig == 0x28635349, hex(sig)
        top = version >> 24
        if top in (2, 4):
            self.major = (version & 0xffff) // 100
        elif top == 1:
            self.major = (version >> 12) & 0xf
        else:
            self.major = version
        p = self.caboff + 0xc
        self.ft_off = u32(self.data, p); p += 4
        p += 4
        self.ft_size = u32(self.data, p); p += 4
        p += 4
        self.dir_count = u32(self.data, p); p += 4
        p += 8
        self.file_count = u32(self.data, p); p += 4
        self.ft_off2 = u32(self.data, p)
        self.ft = [u32(self.data, self.caboff + self.ft_off + i * 4) for i in range(self.dir_count + self.file_count)]
        self.dir_base = os.path.dirname(os.path.abspath(hdr_path))

    def dir_name(self, i):
        return utf16(self.data, self.caboff + self.ft_off + self.ft[i])

    def fd(self, i):
        b = self.caboff + self.ft_off + self.ft_off2 + i * 0x57
        d = self.data
        return dict(flags=u16(d, b), expanded=u64(d, b + 2), compressed=u64(d, b + 0xa),
                    data_offset=u64(d, b + 0x12), md5=d[b + 0x1a:b + 0x2a],
                    name=utf16(d, self.caboff + self.ft_off + u32(d, b + 0x3a)),
                    dir_index=u16(d, b + 0x3e), link_prev=u32(d, b + 0x4c),
                    link_next=u32(d, b + 0x50), link_flags=d[b + 0x54], volume=u16(d, b + 0x55))

    def path(self, i):
        f = self.fd(i)
        parts = []
        d = self.dir_name(f['dir_index'])
        if d:
            parts.append(d)
        parts.append(f['name'])
        return os.path.join(*parts)

    def extract(self, i, outdir):
        f = self.fd(i)
        if f['link_flags'] & 1:
            return self.extract(f['link_prev'], outdir)
        if f['flags'] & 8 or not f['data_offset']:
            return None
        vol = os.path.join(self.dir_base, f'data{f["volume"]}.cab')
        size = f['compressed'] if f['flags'] & 4 else f['expanded']
        with open(vol, 'rb') as vf:
            vf.seek(f['data_offset'])
            raw = vf.read(size)
        if f['flags'] & 4:
            out = bytearray()
            pos = 0
            while pos + 2 <= len(raw):
                n = u16(raw, pos)
                pos += 2
                chunk = raw[pos:pos + n]
                pos += n
                out += zlib.decompressobj(-15).decompress(chunk)
            raw = bytes(out)
        if f['flags'] & 2:
            raw = deobfuscate(raw)
        assert len(raw) == f['expanded'], (i, len(raw), f['expanded'])
        if self.major >= 6 and hashlib.md5(raw).digest() != f['md5']:
            print(f'MD5 mismatch: {i}')
        dest = os.path.join(outdir, self.path(i))
        os.makedirs(os.path.dirname(dest), exist_ok=True)
        with open(dest, 'wb') as o:
            o.write(raw)
        return dest

if __name__ == '__main__':
    cab = Cab(sys.argv[1])
    print(f'version={cab.major} dirs={cab.dir_count} files={cab.file_count}')
    if len(sys.argv) == 2:
        for i in range(cab.file_count):
            f = cab.fd(i)
            print(f'{i:3d} {f["flags"]:04x} {f["expanded"]:12d} {f["compressed"]:12d} vol={f["volume"]} {cab.path(i)}')
    else:
        outdir = sys.argv[2]
        for i in range(cab.file_count):
            try:
                print(cab.extract(i, outdir))
            except Exception as e:
                print(f'FAIL {i} {cab.path(i)}: {e}')
