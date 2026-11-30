#include <stdio.h>
#include <stdlib.h>
#include <string.h>

// Bound argument vectors before handlers allocate legacy stack arrays.
#define MAX_COMMAND_ARGS 4096

int parseArgs(char* origargstr, int (*callback)(int, char**))
{
    char* argstr = strdup(origargstr);
    if (!argstr) return -1;
    size_t capacity = 1;
    for (const char* p = origargstr; *p; p++)
        if (*p == ' ' || *p == '\r' || *p == '\n') {
            if (capacity < MAX_COMMAND_ARGS) capacity++;
        }
    char** argv = malloc(capacity * sizeof(*argv));
    if (!argv) {
        free(argstr);
        return -1;
    }
    int argc = 0;
    char* save = NULL;
    for (char* p = strtok_r(argstr, " \r\n", &save); p; p = strtok_r(NULL, " \r\n", &save)) {
        if (argc == MAX_COMMAND_ARGS) {
            free(argv);
            free(argstr);
            return -1;
        }
        argv[argc++] = p;
    }
    int ret = callback(argc, argc ? argv : NULL);
    free(argv);
    free(argstr);
    return ret;
}
