# -*- coding: utf-8 -*-
"""临时测试：写渲染上下文尺寸，保持N秒后恢复。"""
import ctypes, struct, subprocess, time, sys
k32=ctypes.windll.kernel32
k32.OpenProcess.restype=ctypes.c_void_p
k32.ReadProcessMemory.argtypes=[ctypes.c_void_p,ctypes.c_void_p,ctypes.c_char_p,ctypes.c_size_t,ctypes.POINTER(ctypes.c_size_t)]
k32.WriteProcessMemory.argtypes=[ctypes.c_void_p,ctypes.c_void_p,ctypes.c_char_p,ctypes.c_size_t,ctypes.POINTER(ctypes.c_size_t)]
o=subprocess.check_output(["tasklist","/FO","CSV","/NH"],text=True,errors="ignore")
pid=None
for l in o.splitlines():
    p=l.split('","')
    if len(p)>=2 and p[0].strip('"').lower()=="ffxiv_dx11.exe": pid=int(p[1].strip('"'))
h=k32.OpenProcess(0x1F0FFF,False,pid)
def rd(a,n):
    b=ctypes.create_string_buffer(n);g=ctypes.c_size_t(0)
    if not k32.ReadProcessMemory(ctypes.c_void_p(h),ctypes.c_void_p(a),b,n,ctypes.byref(g)): return None
    return b.raw[:g.value]
def wr(a,data):
    g=ctypes.c_size_t(0)
    return k32.WriteProcessMemory(ctypes.c_void_p(h),ctypes.c_void_p(a),data,len(data),ctypes.byref(g))

CTX = int(sys.argv[1],16) if len(sys.argv)>1 else 0x2327CF116F0
W   = int(sys.argv[2]) if len(sys.argv)>2 else 1971
H   = int(sys.argv[3]) if len(sys.argv)>3 else 1109
DELAY = float(sys.argv[4]) if len(sys.argv)>4 else 10
HOLD  = float(sys.argv[5]) if len(sys.argv)>5 else 10

print(f"等 {DELAY} 秒后写入 {W}x{H}，保持 {HOLD} 秒",flush=True)
time.sleep(DELAY)
SIZE=CTX+0x428
d=rd(SIZE,8)
if not d:
    print("读不到上下文（地址已失效）",flush=True); raise SystemExit
w0,h0=struct.unpack('<II',d)
print(f"原尺寸 {w0}x{h0} → 写入 {W}x{H}",flush=True)
wr(SIZE, struct.pack('<II',W,H))
kept=0
for i in range(int(HOLD*10)):
    time.sleep(0.1)
    dd=rd(SIZE,8)
    if dd:
        a,b=struct.unpack('<II',dd)
        if (a,b)==(W,H): kept+=1
        elif i%10==0:
            print(f"  被改回 {a}x{b} (第{i/10:.0f}秒)",flush=True)
            wr(SIZE, struct.pack('<II',W,H))
print(f"保持结束，{(kept/10):.1f} 秒内值未被覆盖比例: {kept}/{int(HOLD*10)}",flush=True)
wr(SIZE, struct.pack('<II',w0,h0))
print("已恢复原值",flush=True)
k32.CloseHandle(h)