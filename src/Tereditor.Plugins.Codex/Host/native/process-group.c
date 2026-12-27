#include <errno.h>
#include <stdio.h>
#include <unistd.h>

/* Starts Codex in its own process group, so a signal to the group still reaches its descendants after Codex itself has exited.
   It execs instead of using a shell, so the configured executable and arguments are never interpreted. */
int main(int argc, char **argv) {
    if (argc < 2) return 126;
    if (setsid() == -1) {
        perror("Codex process group");
        return 126;
    }
    execv(argv[1], argv + 1);
    int error = errno;
    perror("Codex executable");
    return error == ENOENT ? 127 : 126;
}
