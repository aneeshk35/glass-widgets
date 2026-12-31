#include "csystem.h"
#include <arpa/inet.h>
#include <fcntl.h>
#include <ifaddrs.h>
#include <net/if.h>
#include <netinet/in.h>
#include <string.h>
#include <sys/socket.h>
#include <unistd.h>

int beacon_open(uint16_t port) {
    int fd = socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
    if (fd < 0) return -1;
    int on = 1;
    setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &on, sizeof on);
    setsockopt(fd, SOL_SOCKET, SO_REUSEPORT, &on, sizeof on);
    setsockopt(fd, SOL_SOCKET, SO_BROADCAST, &on, sizeof on);
    struct sockaddr_in addr;
    memset(&addr, 0, sizeof addr);
    addr.sin_family = AF_INET;
    addr.sin_port = htons(port);
    addr.sin_addr.s_addr = htonl(INADDR_ANY);
    if (bind(fd, (struct sockaddr *)&addr, sizeof addr) < 0) { close(fd); return -1; }
    fcntl(fd, F_SETFL, fcntl(fd, F_GETFL) | O_NONBLOCK);
    return fd;
}

int beacon_broadcast(int fd, const void *buf, size_t len, uint16_t port) {
    struct ifaddrs *list = NULL;
    if (getifaddrs(&list) != 0) return 0;
    int sent = 0;
    for (struct ifaddrs *i = list; i; i = i->ifa_next) {
        if (!i->ifa_addr || i->ifa_addr->sa_family != AF_INET) continue;
        if (!(i->ifa_flags & IFF_UP) || !(i->ifa_flags & IFF_BROADCAST) || (i->ifa_flags & IFF_LOOPBACK)) continue;
        if (!i->ifa_broadaddr) continue;
        struct sockaddr_in to = *(struct sockaddr_in *)i->ifa_broadaddr;
        to.sin_port = htons(port);
        if (sendto(fd, buf, len, 0, (struct sockaddr *)&to, sizeof to) == (ssize_t)len) sent++;
    }
    freeifaddrs(list);
    // Loopback too, so two copies of the app on one machine can find each other during testing.
    struct sockaddr_in lo;
    memset(&lo, 0, sizeof lo);
    lo.sin_family = AF_INET;
    lo.sin_port = htons(port);
    lo.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    if (sendto(fd, buf, len, 0, (struct sockaddr *)&lo, sizeof lo) == (ssize_t)len) sent++;
    return sent;
}

long beacon_receive(int fd, void *buf, size_t cap, char *ip_out) {
    struct sockaddr_in from;
    socklen_t flen = sizeof from;
    ssize_t n = recvfrom(fd, buf, cap, 0, (struct sockaddr *)&from, &flen);
    if (n < 0) return -1;
    inet_ntop(AF_INET, &from.sin_addr, ip_out, 64);
    return (long)n;
}
