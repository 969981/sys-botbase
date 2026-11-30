#ifndef LEGACY_SOCKET_H
#define LEGACY_SOCKET_H
#include <stdio.h>
#include <errno.h>
#include <unistd.h>
#include <sys/socket.h>
#include <stdbool.h>

// Legacy replies use a shared stdio stream. Rebind only on the command thread.
// Clear sticky stdio errors from a previously failed client.
static inline int legacy_output_bind(FILE* output, int output_fd, int client_fd)
{
    (void)fflush(output);
    if (dup2(client_fd, output_fd) < 0) return -1;
    clearerr(output);
    return 0;
}

// A client may also be held by the stdout duplicate. shutdown affects the
// socket itself, not just this descriptor, so the peer receives termination.
// The bounded stdout alias is replaced on the next successful rebind.
static inline void legacy_socket_drop(int fd)
{
    (void)shutdown(fd, SHUT_RDWR);
    (void)close(fd);
}
// Synchronous, command-scoped send. No fd ownership transfer, no retry
// after a fatal error. Use actual progress and suppress SIGPIPE where available.
static inline bool legacy_socket_send_all(int fd,const void* data,size_t size,size_t* accepted)
{
    *accepted=0;
    if(fd<0 || (size&&!data)) return false;
    int flags=0;
#ifdef MSG_NOSIGNAL
    flags|=MSG_NOSIGNAL;
#endif
    while(*accepted<size) {
        ssize_t n=send(fd,(const char*)data+*accepted,size-*accepted,flags);
        if(n<0&&errno==EINTR) continue;
        if(n<=0||(size_t)n>size-*accepted) return false;
        *accepted+=(size_t)n;
    }
    return true;
}

// Flush preceding stdio bytes before direct output to preserve ordering.
// Caller serializes both output paths; no fallback after an incomplete frame.
static inline bool legacy_socket_ordered_send(FILE* output,int fd,const void* data,size_t size,size_t* accepted)
{
    *accepted=0;
    if(fd<0||fflush(output)!=0||ferror(output)) return false;
    return legacy_socket_send_all(fd,data,size,accepted);
}

// Capture the socket object, not a reusable integer in the client table.
// The caller owns this descriptor and must close it on completion/replacement.
static inline int legacy_reply_capture(int fd)
{
    return fd < 0 ? -1 : dup(fd);
}

static inline int legacy_reply_done(int fd)
{
    if (fd < 0) return -1;
    const char message[] = "done\n";
    size_t sent = 0;
    int flags = 0;
#ifdef MSG_NOSIGNAL
    flags |= MSG_NOSIGNAL;
#endif
#ifdef MSG_DONTWAIT
    // Never stall the command dispatcher behind an unread asynchronous reply.
    flags |= MSG_DONTWAIT;
#endif
    while (sent < sizeof(message) - 1) {
        ssize_t n = send(fd, message + sent, sizeof(message) - 1 - sent, flags);
        if (n < 0 && errno == EINTR) continue;
        if (n <= 0) {
            // An incomplete untagged frame cannot be recovered safely.
            legacy_socket_drop(fd);
            return -1;
        }
        sent += (size_t)n;
    }
    close(fd);
    return 0;
}
#endif
