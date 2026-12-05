// SPDX-License-Identifier: MIT
#include <iostream>

#include <display_device/windows/win_api_layer.h>

int main()
{
    const display_device::WinApiLayer api;
    const auto paths = api.queryDisplayConfig(display_device::QueryType::Active);
    if (!paths) {
        return 1;
    }

    int emitted = 0;
    for (const auto& path : paths->m_paths) {
        const auto source = api.getDisplayName(path);
        const auto monitor = api.getMonitorDevicePath(path);
        const auto guid = api.getDeviceId(path);
        if (source.empty() || monitor.empty() || guid.empty()) {
            continue;
        }
        std::cout << source << '\t' << monitor << '\t' << guid << '\n';
        ++emitted;
    }
    return emitted > 0 ? 0 : 2;
}
