// 自写 winmm.dll 代理：游戏最早加载 -> hook 游戏 exe 的 NGX GetUI wrapper -> 锁 DLSS 渲染比例。
// freestanding：手写 Win32 声明，不依赖 MSVC CRT。
typedef int BOOL;
typedef unsigned long DWORD;
typedef void* HMODULE;
typedef void* LPVOID;
typedef char CHAR;
typedef unsigned char BYTE;
typedef unsigned int UINT;
typedef unsigned long long SIZE_T;
typedef void* HANDLE;
typedef const char* LPCSTR;

#define APIENTRY __stdcall
#define WINAPI __stdcall
#define TRUE 1
#define FALSE 0
#define INVALID_HANDLE_VALUE ((HANDLE)-1)

extern HMODULE APIENTRY GetModuleHandleA(LPCSTR);
extern void* APIENTRY GetProcAddress(HMODULE, LPCSTR);
extern BOOL   APIENTRY VirtualProtect(LPVOID, SIZE_T, DWORD, DWORD*);
extern void*  APIENTRY VirtualAlloc(void*, SIZE_T, DWORD, DWORD);
extern HANDLE APIENTRY CreateFileA(LPCSTR, DWORD, DWORD, void*, DWORD, DWORD, HANDLE);
extern BOOL   APIENTRY ReadFile(HANDLE, LPVOID, DWORD, DWORD*, void*);
extern BOOL   APIENTRY WriteFile(HANDLE, const void*, DWORD, DWORD*, void*);
extern BOOL   APIENTRY CloseHandle(HANDLE);
extern int    APIENTRY GetModuleFileNameA(HMODULE, CHAR*, DWORD);

#define GENERIC_READ  0x80000000
#define GENERIC_WRITE 0x40000000
#define FILE_SHARE_READ  0x1
#define FILE_SHARE_WRITE 0x2
#define OPEN_EXISTING 3
#define CREATE_ALWAYS 2
#define FILE_ATTRIBUTE_NORMAL 0x80
#define PAGE_READWRITE 0x4
#define PAGE_EXECUTE_READWRITE 0x40
#define MEM_COMMIT 0x1000
#define MEM_RESERVE 0x2000

typedef int (*GETUI_FN)(void*, const char*, unsigned int*);

static unsigned int g_scale = 100;       // 档位比例，从 dss.ini 读
static GETUI_FN g_orig = 0;              // trampoline（指向原函数）
static int g_hookOK = 0;
static int g_fired = 0;
static unsigned char* g_tramp = 0;

static int ieq(const char* a, const char* b) {
    while (*a && *b) { char x=*a,y=*b; if(x>='a'&&x<='z')x-=32; if(y>='a'&&y<='z')y-=32; if(x!=y)return 0; a++;b++; }
    return *a==*b;
}
static void lowercase(CHAR* s) { for (; *s; s++) if (*s>='A'&&*s<='Z') *s+=32; }

// 取游戏目录路径（主 exe 所在目录），追加文件名
static int game_path(const char* file, CHAR* out, int cap) {
    CHAR p[600]; int len = GetModuleFileNameA((HMODULE)0, p, 500);
    if (len <= 0) return 0;
    int i=len; while(i>0 && p[i-1]!='\\' && p[i-1]!='/') i--;
    int j=0; for(int k=0;k<i && j<cap-1;k++){ out[j++]=p[k]; }
    int f=0; while(file[f] && j<cap-1){ out[j++]=file[f++]; }
    out[j]=0; return 1;
}

static void log_msg(const char* msg) {
    CHAR path[600];
    if (!game_path("dss_hook.log", path, 600)) return;
    HANDLE h = CreateFileA(path, GENERIC_WRITE, FILE_SHARE_READ|FILE_SHARE_WRITE, 0, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, 0);
    if (h == INVALID_HANDLE_VALUE) return;
    DWORD w=0; int n=0; while(msg[n]) n++;
    WriteFile(h, msg, n, &w, 0);
    CloseHandle(h);
}

static void refresh_config() {
    CHAR path[600];
    if (!game_path("dss.ini", path, 600)) return;
    HANDLE f = CreateFileA(path, GENERIC_READ, FILE_SHARE_READ|FILE_SHARE_WRITE, 0, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, 0);
    if (f == INVALID_HANDLE_VALUE) return;
    CHAR buf[512]; DWORD r=0; ReadFile(f, buf, 400, &r, 0); CloseHandle(f);
    buf[r]=0; lowercase(buf);
    CHAR* p=buf;
    while (*p) {
        if (p[0]=='s'&&p[1]=='c'&&p[2]=='a'&&p[3]=='l'&&p[4]=='e'&&p[5]=='=') {
            unsigned int v=0; int k=6;
            while(p[k]>='0'&&p[k]<='9'){ v=v*10+(p[k]-'0'); k++; }
            if (v>=50 && v<=100) g_scale=v;
            break;
        }
        p++;
    }
}

// hook 后的 GetUI
static int WINAPI hooked_getui(void* p, const char* name, unsigned int* out) {
    int ret = g_orig(p, name, out);
    if (ret != 1) return ret;
    if (name && g_fired < 3) {
        // 头几次调用记一条日志，证明 hook 生效并暴露真实参数名
        CHAR msg[700]; int n=0;
        const char* pre="FIRED name=";
        while(*pre) msg[n++]=*pre++;
        int k=0; while(name[k] && n<640){ msg[n++]=name[k++]; }
        msg[n]=0; log_msg(msg);
        g_fired++;
    }
    if (!name || g_scale == 100) return ret;  // 100% 无需改

    int isOutW = ieq(name,"OutWidth");
    int isOutH = ieq(name,"OutHeight");
    // 动态：以 DLSS.Get.Dynamic 开头
    int isDyn = 0;
    const char* d="DLSS.Get.Dynamic";
    const char* x=name;
    while(*d && *x){ char a=*d,b=*x; if(a>='A'&&a<='Z')a+=32; if(b>='A'&&b<='Z')b+=32; if(a!=b)break; d++;x++; }
    if (*d==0) isDyn=1;
    // 是否含 Width
    int hasW=0; const char* q=name;
    while(*q){ if(q[0]=='W'&&q[1]=='i'&&q[2]=='d'&&q[3]=='t'&&q[4]=='h'){hasW=1;break;} q++; }

    if (!isOutW && !isOutH && !isDyn) return ret;

    unsigned int w=0,h=0;
    g_orig(p,"Width",&w); g_orig(p,"Height",&h);
    if (w<640||w>7680) w=2560;
    if (h<480||h>4320) h=1440;

    unsigned int target = (unsigned int)((hasW ? w : h) * g_scale / 100);
    if (!target) return ret;
    // 动态 min 留 -1 偏移（DLSSTweaks 做法）
    if (isDyn) {
        const char* m="dlss.get.dynamic.min";
        const char* y=name; int isMin=1;
        while(*m){ char a=*m,b=*y; if(b>='A'&&b<='Z')b+=32; if(a!=b){isMin=0;break;} m++;y++; }
        if (isMin && target>1) target-=1;
    }
    *out = target;
    return ret;
}

// inline hook 目标：游戏 exe 的 NGX GetUI wrapper，RVA 0x205E8C0
static void install_hook() {
    if (g_hookOK) return;
    HMODULE exe = GetModuleHandleA((LPCSTR)0);
    if (!exe) { log_msg("NO_EXE"); return; }
    unsigned char* target = (unsigned char*)exe + 0x205E8C0;
    // 校验目标字节：48 89 5c 24 08 (mov [rsp+8],rbx)
    if (!(target[0]==0x48&&target[1]==0x89&&target[2]==0x5c&&target[3]==0x24&&target[4]==0x08)) {
        log_msg("BYTE_MISMATCH"); return;
    }
    // 分配 trampoline：原5字节 + FF25 00000000 + 8字节绝对地址(target+5)
    // x64 绝对间接跳转：FF 25 00 00 00 00 [8-byte address]  —— 地址紧跟在 6 字节之后
    unsigned char* tr = (unsigned char*)VirtualAlloc(0, 32, MEM_COMMIT|MEM_RESERVE, PAGE_EXECUTE_READWRITE);
    if (!tr) { log_msg("NO_MEM"); return; }
    for (int i=0;i<5;i++) tr[i]=target[i];          // tr[0..4] = 原指令
    tr[5]=0xFF; tr[6]=0x25;                         // jmp qword ptr [rip+0]
    tr[7]=0; tr[8]=0; tr[9]=0; tr[10]=0;            // disp32=0 -> 指向紧随其后的 8 字节
    unsigned long long back = (unsigned long long)(target+5);
    for (int i=0;i<8;i++) tr[11+i]=(unsigned char)(back>>(8*i));  // ★ 偏移11（原14错误）
    g_tramp = tr;
    g_orig = (GETUI_FN)tr;
    // 写 hook: E9 rel32
    DWORD oldp;
    VirtualProtect(target, 5, PAGE_EXECUTE_READWRITE, &oldp);
    long long rel = (long long)hooked_getui - (long long)(target+5);
    target[0]=0xE9;
    for (int i=0;i<4;i++) target[1+i]=(unsigned char)(rel>>(8*i));
    VirtualProtect(target, 5, oldp, &oldp);
    g_hookOK = 1;
    log_msg("HOOK_INSTALLED");
}

BOOL APIENTRY DllMain(HMODULE h, DWORD reason, LPVOID r) {
    // 隔离测试：先不装 hook，只验证 winmm 转发是否稳定
    // if (reason == 1) install_hook();
    return TRUE;
}
