/* Run ONLY on a disposable Windows smoke fixture. Use the actual exported
 * ABI, not the internal archive. No native error may unwind into this host.
 * This probe checks contained failures, not hardware/PANIC recovery. */
#include "pginline.h"
#include <windows.h>
#include <stdio.h>
#include <stdlib.h>
#include <stdbool.h>
#include <string.h>
#include <wchar.h>
#include <io.h>
#include <fcntl.h>

static void require(bool condition,const char *what)
{
    if (!condition) {
        fprintf(stderr,"FAIL: %s (Win32 %lu)\n",what,(unsigned long)GetLastError());
        ExitProcess(1);
    }
}
static char *utf8(const wchar_t *path)
{
    int n = WideCharToMultiByte(CP_UTF8,WC_ERR_INVALID_CHARS,path,-1,NULL,0,NULL,NULL);
    require(n > 0,"measure UTF-8");
    char *p = malloc((size_t)n);
    require(p && WideCharToMultiByte(CP_UTF8,WC_ERR_INVALID_CHARS,path,-1,p,n,NULL,NULL),
        "encode UTF-8");
    for (char *s = p; *s; ++s) if (*s == '\\') *s = '/';
    return p;
}
static void status(int32_t got,int32_t want,pginline_buffer *out)
{
    if (got != want) {
        fprintf(stderr,"PgInline status %d, expected %d: %.*s\n",
            (int)got,(int)want,(int)out->length,out->data ? (char *)out->data : "");
        ExitProcess(1);
    }
    if (want != PGINLINE_OK)
        require(out->data && out->length,"missing contained error diagnostic");
}
static bool contains(const pginline_buffer *out,const char *needle)
{
    size_t n = strlen(needle);
    if (!out->data || n > out->length) return false;
    for (size_t i=0;i<=out->length-n;++i)
        if (!memcmp(out->data+i,needle,n)) return true;
    return false;
}
static size_t query_frame(uint8_t *dest,size_t capacity,const char *sql)
{
    size_t n = strlen(sql)+1;
    require(n+5 <= capacity,"query frame capacity");
    uint32_t size = (uint32_t)n+4;
    dest[0]='Q';dest[1]=(uint8_t)(size>>24);dest[2]=(uint8_t)(size>>16);
    dest[3]=(uint8_t)(size>>8);dest[4]=(uint8_t)size;
    memcpy(dest+5,sql,n);
    return n+5;
}
typedef struct {DWORD caller;unsigned calls;} writer_state;
static int32_t PGINLINE_CALL reject_response(void *context,const uint8_t *data,size_t length)
{
    writer_state *state = context;
    require(GetCurrentThreadId()==state->caller && data && length,
        "stream callback affinity/bytes");
    ++state->calls;
    return 1;
}
static LONG WINAPI host_filter(EXCEPTION_POINTERS *p)
{
    (void)p;
    return EXCEPTION_CONTINUE_SEARCH;
}

int wmain(int argc,wchar_t **argv)
{
    require(argc==4,"usage: windows_failure_probe startup|fatal|writer data runtime");
    bool startup=!wcscmp(argv[1],L"startup"),fatal=!wcscmp(argv[1],L"fatal"),
        writer=!wcscmp(argv[1],L"writer");
    require(startup||fatal||writer,"known failure mode");
    require(pginline_abi_version()==PGINLINE_ABI_VERSION &&
        pginline_buffer_size()==sizeof(pginline_buffer),"DLL ABI");
    char *data=utf8(argv[2]),*runtime=utf8(argv[3]);
    wchar_t cwd[32768],current[32768];
    DWORD cwd_len=GetCurrentDirectoryW(32768,cwd);
    require(cwd_len && cwd_len<32768,"capture host cwd");
    UINT error_mode=GetErrorMode();
    LPTOP_LEVEL_EXCEPTION_FILTER previous_filter=SetUnhandledExceptionFilter(host_filter);
    HANDLE event=CreateEventW(NULL,TRUE,FALSE,NULL);
    HANDLE file=CreateFileW(L"failure-host.txt",GENERIC_READ|GENERIC_WRITE,0,NULL,CREATE_NEW,0,NULL);
    HANDLE mapping=CreateFileMappingW(INVALID_HANDLE_VALUE,NULL,PAGE_READWRITE,0,4096,NULL);
    unsigned char *view=mapping ? MapViewOfFile(mapping,FILE_MAP_WRITE,0,0,0) : NULL;
    unsigned char *memory=VirtualAlloc(NULL,4096,MEM_RESERVE|MEM_COMMIT,PAGE_READWRITE);
    require(event && file!=INVALID_HANDLE_VALUE && mapping && view && memory,"persistent host resources");
    *view=0x63;*memory=0x96;
    DWORD written;
    require(WriteFile(file,"A",1,&written,NULL)&&written==1,"host file before engine");
    DWORD handles_before=0,handles_after=0;
    require(GetProcessHandleCount(GetCurrentProcess(),&handles_before),"host handle count before");
    pginline_buffer out={0};
    int32_t rc=pginline_open(PGINLINE_DEFAULT_SESSION, data,runtime,&out);
    if (startup) {
        status(rc,PGINLINE_STARTUP_FAILED,&out);
        require(contains(&out,"PostgreSQL"),"startup diagnostic");
        printf("Startup diagnostic: %.*s\n",(int)out.length,(char *)out.data);
        pginline_free(out.data);
    } else {
        status(rc,PGINLINE_OK,&out);
        pginline_free(out.data);
        uint8_t packet[128];
        size_t length=query_frame(packet,sizeof(packet),"SELECT 42");
        rc=pginline_exchange(PGINLINE_DEFAULT_SESSION, packet,length,&out);
        status(rc,PGINLINE_OK,&out);
        require(contains(&out,"42"),"real SQL response before failure");
        pginline_free(out.data);
        if (fatal) {
            /* The existing native-ABI fatal probe uses this complete but
             * unsupported frame, solely in a disposable local test host. */
            const uint8_t invalid[]={'?',0,0,0,4};
            rc=pginline_exchange(PGINLINE_DEFAULT_SESSION, invalid,sizeof(invalid),&out);
            status(rc,PGINLINE_ENGINE_FAILED,&out);
            require(contains(&out,"08P01"),"expected protocol FATAL SQLSTATE");
        } else {
            writer_state state={GetCurrentThreadId(),0};
            uint8_t ready=0;
            length=query_frame(packet,sizeof(packet),"SELECT repeat('x', 2 * 1024 * 1024)");
            rc=pginline_exchange_stream(PGINLINE_DEFAULT_SESSION, packet,length,1,reject_response,&state,&ready,&out);
            status(rc,PGINLINE_ENGINE_FAILED,&out);
            require(state.calls==1,"callback rejection delivered exactly once");
        }
        printf("Failure diagnostic: %.*s\n",(int)out.length,(char *)out.data);
        pginline_free(out.data);
        length=query_frame(packet,sizeof(packet),"SELECT 1");
        rc=pginline_exchange(PGINLINE_DEFAULT_SESSION, packet,length,&out);
        status(rc,PGINLINE_INVALID_STATE,&out);
        pginline_free(out.data);
    }
    /* Startup failure has already joined its worker; a poisoned exchange
     * must join on Close without entering PostgreSQL a second time. */
    rc=pginline_close(PGINLINE_DEFAULT_SESSION, &out);status(rc,PGINLINE_OK,&out);pginline_free(out.data);
    rc=pginline_close(PGINLINE_DEFAULT_SESSION, &out);status(rc,PGINLINE_OK,&out);pginline_free(out.data);
    rc=pginline_open(PGINLINE_DEFAULT_SESSION, data,runtime,&out);
    status(rc,PGINLINE_INVALID_STATE,&out);pginline_free(out.data);
    require(GetProcessHandleCount(GetCurrentProcess(),&handles_after),"host handle count after");
    printf("Host kernel handles before=%lu after=%lu\n",(unsigned long)handles_before,(unsigned long)handles_after);
    /* The OS and CRT may cache unrelated process handles; exact counts are
     * evidence, not an identity oracle. Verify the actual host resources. */
    require(GetCurrentDirectoryW(32768,current)==cwd_len&&!wcscmp(cwd,current)&&
        GetErrorMode()==error_mode&&SetUnhandledExceptionFilter(previous_filter)==host_filter,
        "host cwd/error mode/exception filter changed");
    require(*view==0x63&&*memory==0x96&&
        SetEvent(event)&&WaitForSingleObject(event,0)==WAIT_OBJECT_0&&
        WriteFile(file,"B",1,&written,NULL)&&written==1,"host resources after failure");
    require(CloseHandle(event)&&CloseHandle(file)&&UnmapViewOfFile(view)&&
        CloseHandle(mapping)&&VirtualFree(memory,0,MEM_RELEASE),"close host resources");
    free(data);free(runtime);
    puts(startup?"PASS: windows-dll-startup-resource-cleanup":
         fatal?"PASS: windows-dll-fatal-protocol-contained":
         "PASS: windows-dll-callback-failure-contained");
    return 0;
}
