// 安全版 winmm.dll 代理：DllMain 只开线程；线程延迟后 hook NGX GetUI；hook 内纯内存操作无IO。
typedef int BOOL; typedef unsigned long DWORD; typedef void* HMODULE; typedef void* LPVOID;
typedef char CHAR; typedef unsigned char BYTE; typedef unsigned long long SIZE_T; typedef void* HANDLE; typedef const char* LPCSTR;
#define APIENTRY __stdcall
#define WINAPI __stdcall
#define TRUE 1
#define FALSE 0
#define INVALID_HANDLE_VALUE ((HANDLE)-1)
#define NULL_THREAD 0

extern HMODULE APIENTRY GetModuleHandleA(LPCSTR);
extern HMODULE APIENTRY LoadLibraryA(LPCSTR);
extern void* APIENTRY GetProcAddress(HMODULE, LPCSTR);
extern BOOL APIENTRY VirtualProtect(LPVOID, SIZE_T, DWORD, DWORD*);
extern void* APIENTRY VirtualAlloc(void*, SIZE_T, DWORD, DWORD);
extern HANDLE APIENTRY CreateFileA(LPCSTR, DWORD, DWORD, void*, DWORD, DWORD, HANDLE);
extern BOOL APIENTRY ReadFile(HANDLE, LPVOID, DWORD, DWORD*, void*);
extern BOOL APIENTRY CloseHandle(HANDLE);
extern void APIENTRY Sleep(DWORD);
extern HANDLE APIENTRY CreateThread(void*, SIZE_T, void*(WINAPI*)(void*), void*, DWORD, DWORD*);
extern int APIENTRY GetModuleFileNameA(HMODULE, CHAR*, DWORD);
#define GENERIC_READ 0x80000000
#define FILE_SHARE_READ 0x1
#define FILE_SHARE_WRITE 0x2
#define OPEN_EXISTING 3
#define FILE_ATTRIBUTE_NORMAL 0x80
#define PAGE_READWRITE 0x4
#define PAGE_EXECUTE_READWRITE 0x40
#define MEM_COMMIT 0x1000
#define MEM_RESERVE 0x2000

typedef int (*GETUI_FN)(void*, const char*, unsigned int*);

static unsigned int g_scale = 100;     // 档位比例，线程周期更新
static GETUI_FN g_orig = 0;
static int g_hookOK = 0;
static unsigned int g_hits = 0;

static int ieq(const char* a, const char* b) {
    while (*a && *b) { char x=*a,y=*b; if(x>='a'&&x<='z')x-=32; if(y>='a'&&y<='z')y-=32; if(x!=y)return 0; a++;b++; }
    return *a==*b;
}
static void lower(CHAR* s){ for(;*s;s++) if(*s>='A'&&*s<='Z') *s+=32; }

// hook 内纯计算：无任何 IO/CRT 调用
static int WINAPI hooked_getui(void* p, const char* name, unsigned int* out) {
    int ret = g_orig(p, name, out);
    if (ret != 1 || !name) return ret;
    g_hits++;
    if (g_scale == 100) return ret;

    int isOutW = ieq(name,"OutWidth");
    int isOutH = ieq(name,"OutHeight");
    // 是否 subrect 渲染尺寸（新版 DLSS 实际用的）
    int isSubW = ieq(name,"DLSS.Render.Subrect.Dimensions.Width");
    int isSubH = ieq(name,"DLSS.Render.Subrect.Dimensions.Height");
    if (!isOutW && !isOutH && !isSubW && !isSubH) return ret;

    unsigned int w=0,h=0;
    g_orig(p,"Width",&w); g_orig(p,"Height",&h);
    if (w<640||w>7680) w=2560;
    if (h<480||h>4320) h=1440;
    int isW = isOutW || isSubW;
    unsigned int target = (unsigned int)((isW ? w : h) * g_scale / 100);
    if (target) *out = target;
    return ret;
}

static void install_hook() {
    if (g_hookOK) return;
    HMODULE exe = GetModuleHandleA((LPCSTR)0);
    if (!exe) return;
    unsigned char* target = (unsigned char*)exe + 0x205E8C0;  // NGX GetUI wrapper
    if (!(target[0]==0x48&&target[1]==0x89&&target[2]==0x5c&&target[3]==0x24&&target[4]==0x08)) return;
    unsigned char* tr = (unsigned char*)VirtualAlloc(0,32,MEM_COMMIT|MEM_RESERVE,PAGE_EXECUTE_READWRITE);
    if (!tr) return;
    for(int i=0;i<5;i++) tr[i]=target[i];
    tr[5]=0xFF; tr[6]=0x25; tr[7]=tr[8]=tr[9]=tr[10]=0;
    unsigned long long back=(unsigned long long)(target+5);
    for(int i=0;i<8;i++) tr[11+i]=(unsigned char)(back>>(8*i));
    g_orig=(GETUI_FN)tr;
    DWORD oldp; VirtualProtect(target,5,PAGE_EXECUTE_READWRITE,&oldp);
    long long rel=(long long)hooked_getui-(long long)(target+5);
    target[0]=0xE9; for(int i=0;i<4;i++) target[1+i]=(unsigned char)(rel>>(8*i));
    VirtualProtect(target,5,oldp,&oldp);
    g_hookOK=1;
}

// 读 ini 缓存比例（线程里做，不在 hook 热路径）
static void refresh_scale() {
    CHAR path[600];
    int len=GetModuleFileNameA((HMODULE)0,path,500);
    if(len<=0) return;
    int i=len; while(i>0 && path[i-1]!='\\' && path[i-1]!='/') i--;
    const char* fn="dlsstweaks.ini"; int j=0;
    for(int k=0;k<i && j<590;k++) path[j++]=path[k];
    while(*fn && j<590) path[j++]=*fn++;
    path[j]=0;
    HANDLE f=CreateFileA(path,GENERIC_READ,FILE_SHARE_READ|FILE_SHARE_WRITE,0,OPEN_EXISTING,FILE_ATTRIBUTE_NORMAL,0);
    if(f==INVALID_HANDLE_VALUE) return;
    CHAR buf[512]; DWORD r=0; ReadFile(f,buf,400,&r,0); CloseHandle(f);
    buf[r]=0; lower(buf);
    CHAR* p=buf;
    while(*p){
        if(p[0]=='b'&&p[1]=='a'&&p[2]=='l'&&p[3]=='a'&&p[4]=='n'&&p[5]=='c'&&p[6]=='e'&&p[7]=='d'&&p[8]=='='){
            unsigned int v=0; int k=9;
            while(p[k]>='0'&&p[k]<='9'){v=v*10+(p[k]-'0');k++;}
            if(p[k]=='.'){k++; if(p[k]>='0'&&p[k]<='9') v=v*10+(p[k]-'0');}
            if(v>=50&&v<=100) g_scale=v;
            break;
        }
        p++;
    }
}

static void* WINAPI worker(void* arg) {
    Sleep(2000);          // 避开 Loader Lock + 等游戏初始化
    refresh_scale();
    install_hook();
    for(;;){
        Sleep(1000);
        refresh_scale();  // 每秒刷新档位 -> 实现热切换
    }
    return 0;
}

BOOL APIENTRY DllMain(HMODULE h, DWORD reason, LPVOID r) {
    if (reason == 1) CreateThread(0,0,worker,0,0,0);  // 只开线程
    return TRUE;
}
