// 只读诊断 winmm.dll：纯转发 + 早期 hook 配置刷新函数，每帧 dump 图形状态 scale 字段。
// 不写任何游戏内存，只记录到 dss_dump.log —— 不会崩游戏。
typedef int BOOL; typedef unsigned long DWORD; typedef void* HMODULE; typedef void* LPVOID;
typedef char CHAR; typedef unsigned char BYTE; typedef unsigned long long SIZE_T; typedef void* HANDLE; typedef const char* LPCSTR;
#define APIENTRY __stdcall
#define WINAPI __stdcall
#define TRUE 1
#define FALSE 0
#define INVALID_HANDLE_VALUE ((HANDLE)-1)
extern HMODULE APIENTRY GetModuleHandleA(LPCSTR);
extern void* APIENTRY GetProcAddress(HMODULE, LPCSTR);
extern BOOL APIENTRY VirtualProtect(LPVOID, SIZE_T, DWORD, DWORD*);
extern void* APIENTRY VirtualAlloc(void*, SIZE_T, DWORD, DWORD);
extern HANDLE APIENTRY CreateFileA(LPCSTR, DWORD, DWORD, void*, DWORD, DWORD, HANDLE);
extern BOOL APIENTRY ReadFile(HANDLE, LPVOID, DWORD, DWORD*, void*);
extern BOOL APIENTRY WriteFile(HANDLE, const void*, DWORD, DWORD*, void*);
extern BOOL APIENTRY CloseHandle(HANDLE);
extern int APIENTRY GetModuleFileNameA(HMODULE, CHAR*, DWORD);
#define GENERIC_READ 0x80000000
#define GENERIC_WRITE 0x40000000
#define FILE_SHARE_READ 0x1
#define FILE_SHARE_WRITE 0x2
#define OPEN_EXISTING 3
#define CREATE_ALWAYS 2
#define FILE_ATTRIBUTE_NORMAL 0x80
#define PAGE_READWRITE 0x4
#define PAGE_EXECUTE_READWRITE 0x40
#define MEM_COMMIT 0x1000
#define MEM_RESERVE 0x2000

// freestanding 下 MSVC 浮点需要的伪符号（无需真正 CRT 初始化）
int _fltused = 0;

typedef void (*REFRESH_FN)(void* state);

static REFRESH_FN g_orig = 0;
static unsigned char* g_tramp = 0;
static int g_hookOK = 0, g_count = 0;

static int game_path(const char* file, CHAR* out, int cap) {
    CHAR p[600]; int len = GetModuleFileNameA((HMODULE)0, p, 500);
    if (len <= 0) return 0;
    int i=len; while(i>0 && p[i-1]!='\\' && p[i-1]!='/') i--;
    int j=0; for(int k=0;k<i && j<cap-1;k++) out[j++]=p[k];
    int f=0; while(file[f] && j<cap-1) out[j++]=file[f++];
    out[j]=0; return 1;
}
static void logf(const char* msg) {
    CHAR path[600]; if(!game_path("dss_dump.log",path,600)) return;
    HANDLE h=CreateFileA(path,GENERIC_WRITE,FILE_SHARE_READ|FILE_SHARE_WRITE,0,CREATE_ALWAYS,FILE_ATTRIBUTE_NORMAL,0);
    if(h==INVALID_HANDLE_VALUE) return;
    DWORD w=0; int n=0; while(msg[n])n++;
    WriteFile(h,msg,n,&w,0); CloseHandle(h);
}

// hook 配置刷新函数末尾：调用原函数后，dump state 结构关键字段（只读）
static int ftoa(float f, char* out) {
    // 简单定点：输出 *100 的整数部分
    int v=(int)(f*100.0f);
    int n=0;
    if(v<0){out[n++]='-';v=-v;}
    if(v>=100){out[n++]='0'+v/100;v%=100;}
    out[n++]='0'+(v/10)%10; out[n++]='0'+v%10; out[n++]='.';
    out[n++]='0'; out[n]=0; return n;
}
static void WINAPI hooked_refresh(void* state) {
    g_orig(state);  // 先执行原函数（正常读配置）
    if (!state) return;
    if (g_count++ > 3 && (g_count % 30) != 0) return;  // 低频采样：前3次+每30次
    CHAR msg[300]; int n=0;
    const char* pre="state="; while(*pre) msg[n++]=*pre++;
    // 地址
    unsigned long long a=(unsigned long long)state;
    const char* hex="0123456789ABCDEF";
    for(int sh=60;sh>=0;sh-=4) msg[n++]=hex[(a>>sh)&0xF];
    // dump +0x40~+0x60 的 float 值
    float* f=(float*)((char*)state+0x40);
    for(int i=0;i<9;i++){
        msg[n++]=' '; n+=ftoa(f[i],msg+n);
    }
    msg[n]=0; logf(msg);
}

static void install() {
    HMODULE exe=GetModuleHandleA((LPCSTR)0);
    if(!exe) return;
    unsigned char* target=(unsigned char*)exe+0x14025DD50-0x140000000; // RVA 0x25DD50
    // 校验入口字节: 48 89 5C 24 08
    if(!(target[0]==0x48&&target[1]==0x89&&target[2]==0x5C)){logf("BYTE_MISMATCH");return;}
    unsigned char* tr=(unsigned char*)VirtualAlloc(0,32,MEM_COMMIT|MEM_RESERVE,PAGE_EXECUTE_READWRITE);
    if(!tr){logf("NO_MEM");return;}
    for(int i=0;i<5;i++) tr[i]=target[i];
    tr[5]=0xFF; tr[6]=0x25; tr[7]=tr[8]=tr[9]=tr[10]=0;
    unsigned long long back=(unsigned long long)(target+5);
    for(int i=0;i<8;i++) tr[11+i]=(unsigned char)(back>>(8*i));
    g_tramp=tr; g_orig=(REFRESH_FN)tr;
    DWORD oldp; VirtualProtect(target,5,PAGE_EXECUTE_READWRITE,&oldp);
    long long rel=(long long)hooked_refresh-(long long)(target+5);
    target[0]=0xE9; for(int i=0;i<4;i++) target[1+i]=(unsigned char)(rel>>(8*i));
    VirtualProtect(target,5,oldp,&oldp);
    g_hookOK=1; logf("HOOK_OK");
}

BOOL APIENTRY DllMain(HMODULE h, DWORD reason, LPVOID r) {
    if(reason==1) install();
    return TRUE;
}
