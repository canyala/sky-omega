// What does waitid(P_ALL, WEXITED | WNOHANG | WNOWAIT) say of a child that is stopped, and of one that has exited?
// It is the call of .NET's SystemNative_WaitIdAnyExitedNoHangNoWait.
#include <signal.h>
#include <stdio.h>
#include <string.h>
#include <sys/wait.h>
#include <unistd.h>
#include <errno.h>
static void ask(const char* when) {
    siginfo_t si; memset(&si, 0, sizeof si);
    int r = waitid(P_ALL, 0, &si, WEXITED | WNOHANG | WNOWAIT);
    printf("%s: waitid returned %d, errno %d, si_pid %d, si_code %d, si_status %d\n", when, r, r ? errno : 0, (int)si.si_pid, si.si_code, si.si_status);
}
int main(void) {
    pid_t child = fork();
    if (child == 0) { for (;;) pause(); }
    printf("child %d\n", (int)child);
    ask("running");
    kill(child, SIGSTOP); usleep(200000);
    ask("stopped");
    ask("stopped, asked again");
    int status; pid_t w = waitpid(child, &status, WNOHANG);
    printf("waitpid(child, WNOHANG) while stopped: %d\n", (int)w);
    kill(child, SIGKILL); usleep(200000);
    ask("killed");
    w = waitpid(child, &status, WNOHANG);
    printf("waitpid(child, WNOHANG) after the kill: %d\n", (int)w);
    ask("reaped");
    return 0;
}
