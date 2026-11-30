# Phase 10A — device performance probe

618af9b release run 46357577418 passed 10/10; stress 46357577362 passed both 100k and 1M with zero errors. Host profile parser 4 valid/13 invalid passed. 32 KiB safe Fast 74 requests/3.272 ms, verified large 1 request/0.445 ms (host). API 920 -> 974, zero missing/changed. Fast firmware runtime CPU/temperature, old DLL physical compatibility and USB throughput not certified.

DevicePerformance is a framework-dependent .NET 10 tool using the actual enhanced async DLL. No configure, controller or memory write commands. Stop other clients and use own device. Install a selected firmware ZIP and reboot before a test. Firmware label is provided by operator, not detected; compare with same device/game/network and repeated runs. Start with version-only. Optional memory range must be known readable and stable for the selected game; report checks length only because live memory may change. No memory bytes or target address stored in report. USB cancellation is cooperative between blocking native operations, not immediate. Use appropriate libusb driver; install .NET 10 runtime. Run tool from extracted device-probe ZIP or `dotnet run --project tests/DevicePerformance -c Release -- ...`.

Windows PowerShell (substitute actual Switch IP and USB port):
```powershell
dotnet DevicePerformance.dll wifi 192.168.1.123 6000 legacy legacy-firmware 1000 legacy-fw-legacy-host.json
# Install Wi-Fi Fast ZIP, reboot; retain same DLL settings to isolate firmware:
dotnet DevicePerformance.dll wifi 192.168.1.123 6000 legacy fast-firmware 1000 fast-fw-legacy-host.json
# Same firmware, Fast DLL:
dotnet DevicePerformance.dll wifi 192.168.1.123 6000 fast fast-firmware 1000 fast-fw-fast-host.json
# USB (port identifier from LibUsbDotNet setup, not TCP port):
dotnet DevicePerformance.dll usb 1 legacy legacy-firmware 1000 usb-legacy.json
dotnet DevicePerformance.dll usb 1 fast fast-firmware 1000 usb-fast.json
```

For optional memory benchmarking append HEX_ADDRESS SIZE, and append large only for confirmed large-read-capable Wi-Fi Fast. Use an explicit valid address; do not blindly copy addresses across titles/versions. 32 KiB maximum per operation; default 448B chunk limit unless large flag. Report contains throughput, P50/P95/P99/max, elapsed, errors, version, host profile and process allocation. This cannot measure firmware CPU or isolate old DLL ABI. To compare true original DLL on hardware use original application separately. No new wire protocol or shipping transport changes. CI tests tool against known localhost version and memory fixture, validates exact bytes and 74/1 request counts. Add portable framework-dependent DLL tool to release and joint bundle, with manifest SHA256. Do not claim real hardware data from CI.
