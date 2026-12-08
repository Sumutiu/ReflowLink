# Allow two PC410s on one serial port (different addresses)

## Why
The *Second PC410* bed mode needs a second serial port. PC410s are multidrop (address 00–99 in
every frame), so two controllers can share one RS485 bus. Some devices also answer two
addresses on one port. One example is a TFT35-based oven controller that emulates two PC410s
over a single USB CDC port. Its USB chip has room for only one virtual COM port that Windows will
open (usbser needs the interrupt endpoint).

Today ReflowLink refuses that setup ("Each PC410 needs its own serial port"), and a second
`SerialPort` on the same COM name would fail to open anyway.

## What
```
Top IR  ── Pc410Client(addr 01) ─┐
                                 ├─ SharedSerialTransport handles ─ one SerialPort (COMx)
Bed     ── Pc410Client(addr 02) ─┘        common BusLock = SyncRoot
```
- `SharedSerialTransport` (Transports.cs): handles on one `SerialTransport` per port name,
  counted by reference. The port opens with the first handle and closes with the last. A second
  handle must use the same baud rate and line settings.
- `Pc410Client`: on a shared port, `SyncRoot` is the port's common lock, so a request/reply of
  one controller never interleaves with the other's. Clients on their own port behave as before.
- `DeviceService.ConnectAsync`: serial links go through `SharedSerialTransport.Acquire`.
- `MainForm`: the "Same serial port" refusal becomes "Same port and address", which only refuses
  the same address on the same port.
- Settings hints and README updated. New self-test: handles share the lock, a baud mismatch
  throws, and the port is released with the last handle.

## Behaviour
- Separate ports: unchanged. Each port gets its own lock, as before.
- Shared port: one request at a time on the wire, so each controller is polled about half as
  often at the same poll interval.
- Disconnecting one controller leaves the port open for the other.

## Not tested
Written without a Windows build machine: not yet compiled or run. Please build, run the self
tests, and try two simulators plus a real shared port before merging.
