#pragma once
#include <winsock2.h>
#include <ws2tcpip.h>
#include <mstcpip.h>
#include <winhttp.h>
#include <atomic>
#include <cstdint>
#include <memory>
#include <string>
#include <vector>
#pragma comment(lib, "winhttp.lib")
#pragma comment(lib, "ws2_32.lib")

namespace hp_relay {
// Both the lobby and game use the same transport, including during reconnect.
// HTTPS selects WinHTTP's certificate-validated WebSocket on the HTTPS port.
// A failed upgrade must never retry in plaintext or send a ticket to a redirect.
class Stream {
    SOCKET tcp = INVALID_SOCKET;
    HINTERNET session = nullptr, connection = nullptr;
    std::atomic<HINTERNET> ws{nullptr};

    bool Upgrade(const std::string& host, int port) {
        session = WinHttpOpen(L"HeroesPost/1", WINHTTP_ACCESS_TYPE_DEFAULT_PROXY, nullptr, nullptr, 0);
        if (!session) return false;
        WinHttpSetTimeouts(session, 5000, 5000, 15000, 15000);
        const int n = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, host.c_str(), -1, nullptr, 0);
        if (!n) return false;
        std::wstring domain(n, L'\0');
        MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, host.c_str(), -1, domain.data(), n);
        connection = WinHttpConnect(session, domain.c_str(), static_cast<INTERNET_PORT>(port), 0);
        if (!connection) return false;
        const auto request = WinHttpOpenRequest(connection, L"GET", L"/api/relay/socket", nullptr,
            WINHTTP_NO_REFERER, WINHTTP_DEFAULT_ACCEPT_TYPES, WINHTTP_FLAG_SECURE);
        if (!request) return false;
        DWORD policy = WINHTTP_OPTION_REDIRECT_POLICY_NEVER, status = 0, size = sizeof status;
        if (WinHttpSetOption(request, WINHTTP_OPTION_REDIRECT_POLICY, &policy, sizeof policy) &&
            WinHttpSetOption(request, WINHTTP_OPTION_UPGRADE_TO_WEB_SOCKET, nullptr, 0) &&
            WinHttpSendRequest(request, nullptr, 0, nullptr, 0, 0, 0) && WinHttpReceiveResponse(request, nullptr) &&
            WinHttpQueryHeaders(request, WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
                nullptr, &status, &size, nullptr) && status == 101)
            ws = WinHttpWebSocketCompleteUpgrade(request, 0);
        WinHttpCloseHandle(request);
        return ws.load() != nullptr;
    }
    bool Tcp(const std::string& host, int port) {
        addrinfo hints{}; hints.ai_family = AF_INET; hints.ai_socktype = SOCK_STREAM; hints.ai_protocol = IPPROTO_TCP;
        addrinfo* found = nullptr;
        if (getaddrinfo(host.c_str(), std::to_string(port).c_str(), &hints, &found) || !found) return false;
        tcp = socket(found->ai_family, found->ai_socktype, found->ai_protocol);
        const bool ok = tcp != INVALID_SOCKET && connect(tcp, found->ai_addr, static_cast<int>(found->ai_addrlen)) == 0;
        freeaddrinfo(found);
        if (!ok) return false;
        BOOL yes = TRUE; setsockopt(tcp, IPPROTO_TCP, TCP_NODELAY, reinterpret_cast<const char*>(&yes), sizeof yes);
        tcp_keepalive alive{1, 15000, 3000}; DWORD unused = 0;
        WSAIoctl(tcp, SIO_KEEPALIVE_VALS, &alive, sizeof alive, nullptr, 0, &unused, nullptr, nullptr);
        return true;
    }
public:
    static std::shared_ptr<Stream> Dial(const std::string& host, int port, bool secure) {
        auto stream = std::make_shared<Stream>();
        if (secure ? stream->Upgrade(host, port) : stream->Tcp(host, port)) return stream;
        return {};
    }
    ~Stream() {
        if (tcp != INVALID_SOCKET) closesocket(tcp);
        if (auto s = ws.exchange(nullptr)) WinHttpCloseHandle(s);
        if (connection) WinHttpCloseHandle(connection);
        if (session) WinHttpCloseHandle(session);
    }
    void Stop() {
        if (tcp != INVALID_SOCKET) shutdown(tcp, SD_BOTH);
        if (auto s = ws.exchange(nullptr)) WinHttpCloseHandle(s);
    }
    bool Send(const std::vector<std::uint8_t>& frame) {
        if (auto s = ws.load())
            return WinHttpWebSocketSend(s, WINHTTP_WEB_SOCKET_BINARY_MESSAGE_BUFFER_TYPE,
                const_cast<std::uint8_t*>(frame.data()), static_cast<DWORD>(frame.size())) == NO_ERROR;
        if (tcp == INVALID_SOCKET) return false;
        size_t done = 0;
        while (done < frame.size()) {
            const int n = send(tcp, reinterpret_cast<const char*>(frame.data() + done), static_cast<int>(frame.size() - done), 0);
            if (n <= 0) return false;
            done += static_cast<size_t>(n);
        }
        return true;
    }
    bool Read(std::uint8_t* p, size_t n) {
        while (n) {
            if (auto s = ws.load()) {
                DWORD got = 0; WINHTTP_WEB_SOCKET_BUFFER_TYPE type{};
                if (WinHttpWebSocketReceive(s, p, static_cast<DWORD>(n), &got, &type) != NO_ERROR ||
                    (type != WINHTTP_WEB_SOCKET_BINARY_MESSAGE_BUFFER_TYPE && type != WINHTTP_WEB_SOCKET_BINARY_FRAGMENT_BUFFER_TYPE)) return false;
                p += got; n -= got;
            } else {
                if (tcp == INVALID_SOCKET) return false;
                const int got = recv(tcp, reinterpret_cast<char*>(p), static_cast<int>(n), 0);
                if (got <= 0) return false;
                p += got; n -= static_cast<size_t>(got);
            }
        }
        return true;
    }
};
}
