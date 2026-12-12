import struct, sys

path = sys.argv[1]
data = open(path, "rb").read()
e_lfanew = struct.unpack_from("<I", data, 0x3C)[0]
assert data[e_lfanew:e_lfanew+4] == b"PE\0\0", "not PE"
coff = e_lfanew + 4
num_sections = struct.unpack_from("<H", data, coff + 2)[0]
opt_size = struct.unpack_from("<H", data, coff + 16)[0]
opt = coff + 20
magic = struct.unpack_from("<H", data, opt)[0]
is64 = magic == 0x20b
ddoff = opt + (112 if is64 else 96)
exp_rva, exp_size = struct.unpack_from("<II", data, ddoff)

# section table
sec = opt + opt_size
sections = []
for i in range(num_sections):
    s = sec + i * 40
    name = data[s:s+8].rstrip(b"\0").decode("ascii", "replace")
    vsize, vaddr, rsize, raddr = struct.unpack_from("<IIII", data, s + 8)
    sections.append((name, vaddr, vsize, raddr))

def rva2off(rva):
    for name, va, vs, ra in sections:
        if va <= rva < va + max(vs, 1):
            return ra + (rva - va)
    return None

eo = rva2off(exp_rva)
base = struct.unpack_from("<I", data, eo + 12)[0] if False else 0
num_funcs = struct.unpack_from("<I", data, eo + 20)[0]
num_names = struct.unpack_from("<I", data, eo + 24)[0]
func_tbl = rva2off(struct.unpack_from("<I", data, eo + 28)[0])
name_tbl = rva2off(struct.unpack_from("<I", data, eo + 32)[0])
ord_tbl = rva2off(struct.unpack_from("<I", data, eo + 36)[0])

names = []
for i in range(num_names):
    nrva = struct.unpack_from("<I", data, name_tbl + i * 4)[0]
    noff = rva2off(nrva)
    end = data.index(b"\0", noff)
    n = data[noff:end].decode("ascii", "replace")
    ordinal = struct.unpack_from("<H", data, ord_tbl + i * 2)[0]
    frva = struct.unpack_from("<I", data, func_tbl + ordinal * 4)[0]
    names.append((n, frva))

print(f"DLL: {path}")
print(f"exports: {num_names} named / {num_funcs} functions")
print("--- NGX / Parameter / NGX_D3D11 exports ---")
for n, rva in names:
    if n.startswith("NVSDK_NGX") or n.startswith("nvngx") or "NGX" in n:
        print(f"0x{rva:08X}  {n}")
