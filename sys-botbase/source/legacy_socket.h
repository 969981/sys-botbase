#ifndef LEGACY_SOCKET_H
#define LEGACY_SOCKET_H
#include <stdio.h>
#include <unistd.h>
#include <sys/socket.h>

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
#endif
