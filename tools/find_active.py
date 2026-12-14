# -*- coding: utf-8 -*-
"""检测哪些渲染尺寸结构的 +0x38/+0x3c 随 DRS 变化（活跃渲染目标）。"""
import ctypes, sys, time, struct
import numpy as np

k32 = ctypes.windll.kernel32
k32.VirtualQueryEx.restype = ctypes.c_size_t
k32.OpenProcess.restype = ctypes.c_void_p
k32.ReadProcessMemory.argtypes=[ctypes.c_void_p,ctypes.c_void_p,ctypes.c_char_p,ctypes.c_size_t,ctypes.POINTER(ctypes.c_size_t)]
class MBI(ctypes.Structure):
    _fields_=[("Base",ctypes.c_void_p),("AllocBase",ctypes.c_void_p),("AllocProtect",ctypes.c_ulong),
              ("RegionSize",ctypes.c_size_t),("State",ctypes.c_ulong),("Protect",ctypes.c_ulong),("Type",ctypes.c_ulong)]
READABLE={0x02,0x04,0x08,0x10,0x20,0x40,0x80}

def find_pid():
    import subprocess
    o=subprocess.check_output(["tasklist","/FO","CSV","/NH"],text=True,errors="ignore")
    for l in o.splitlines():
        p=l.split('","')
        if len(p)>=2 and p[0].strip('"').lower()=="ffxiv_dx11.exe":
            return int(p[1].strip('"'))
    return None

def collect(h, OUTW=2560, OUTH=1440):
    res={}
    a=0; m=MBI()
    while a<0x7FFFFFFFFFFF:
        if not k32.VirtualQueryEx(ctypes.c_void_p(h),ctypes.c_void_p(a),ctypes.byref(m),ctypes.sizeof(m)): break
        base=int(m.Base or 0); sz=int(m.RegionSize or 0)
        if base==0 and sz==0: break
        if m.State==0x1000 and m.Protect in READABLE and sz>0:
            sc=min(sz,128*1024*1024)
            buf=ctypes.create_string_buffer(sc); got=ctypes.c_size_t(0)
            if k32.ReadProcessMemory(ctypes.c_void_p(h),ctypes.c_void_p(base),buf,sc,ctypes.byref(got)):
                arr=np.frombuffer(buf.raw[:got.value],dtype=np.uint8)
                n=(len(arr)//4)*4
                u=np.frombuffer(arr[:n].tobytes(),dtype='<u4')
                if len(u)>=2:
                    mask=(u[:-1]==OUTW)&(u[1:]==OUTH)
                    for i in np.nonzero(mask)[0]:
                        sa=base+int(i)*4-0x40
                        # 读 +0x38/+0x3c
                        b2=ctypes.create_string_buffer(0x50); g2=ctypes.c_size_t(0)
                        if k32.ReadProcessMemory(ctypes.c_void_p(h),ctypes.c_void_p(sa),b2,0x50,ctypes.byref(g2)):
                            rw,rh=struct.unpack_from('<II',b2.raw,0x38)
                            if 640<=rw<=OUTW and 360<=rh<=OUTH:
                                res[sa]=(rw,rh)
        a=base+sz
        if a<=base: break
    return res

def main():
    pid=find_pid()
    if not pid: print("游戏未运行"); return
    h=k32.OpenProcess(0x0410,False,pid)
    print("采样1...",flush=True)
    s1=collect(h)
    print(f"  结构数={len(s1)}  现在请移动！",flush=True)
    for i in range(10,0,-1):
        print(f"  倒计时 {i}s",flush=True); time.sleep(1)
    print("采样2...",flush=True)
    s2=collect(h)
    print(f"  结构数={len(s2)}",flush=True)
    print("\n=== 尺寸发生变化的结构（活跃渲染目标）===",flush=True)
    changed=[]
    for sa in s1:
        if sa in s2 and s1[sa]!=s2[sa]:
            changed.append((sa,s1[sa],s2[sa]))
    changed.sort(key=lambda x: -(abs(x[2][0]-x[1][0])))
    for sa,a1,a2 in changed[:30]:
        print(f"  0x{sa:X}  {a1[0]}x{a1[1]} -> {a2[0]}x{a2[1]}   (+0x38 地址=0x{sa+0x38:X})",flush=True)
    if not changed:
        print("  无变化（可能已降到底或未移动）",flush=True)
    k32.CloseHandle(h)

if __name__=="__main__": main()