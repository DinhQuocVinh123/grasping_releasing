#!/usr/bin/env python3
"""
Put the Arduino Mega on ANOTHER computer (e.g. a laptop that can power both the Mega and
the ESP32) and still drive it from the relay on the PC.

    PC: glove_serial_bridge.py --port udp:<laptop>
          --UDP 5030, one text line per packet-->  laptop: this script  --USB serial-->  Mega
          <--UDP, one line per packet (D lines, prints)--

Run on the laptop:
    python serial_udp_link.py                   # NO Mega: only print every H line that arrives
    pip install pyserial                        # (only needed with --port)
    python serial_udp_link.py --list            # which COM port is the Mega?
    python serial_udp_link.py --port COM5       # also pass the lines on to the Mega
Then on the PC:
    python glove_serial_bridge.py --port udp:<laptop name or IP>

Each UDP packet from the PC is written to the Mega as is (the relay's H lines); each line
the Mega prints is sent back to whoever sent the last packet (the relay).

Safety: if the PC has been silent for --timeout s (default 0.2; Wi-Fi drop, relay closed),
this script itself sends the REST line (no fingertip press, dorsal at --rest-bar) to the
Mega, 20 times a second, until the PC talks again -- the Mega never keeps an old force.
It prints "--- relay silent -> sending REST to the Mega" then. On Ctrl+C it sends REST a few times, too.
Every line the Mega sends is printed here as is (--quiet: don't), and forwarded to the relay.
Windows asks once to let Python through the firewall: allow it, or nothing arrives.
"""
import argparse
import socket
import time

PORT = 5030


def rest_line(rest_bar):
    body = "H,0,0.0000,0.0000,0.0000,%.4f,0.0000,0.0000,0.0000,%.4f" % (rest_bar, rest_bar)
    cs = 0
    for ch in body:
        cs ^= ord(ch)
    return ("%s*%02X\n" % (body, cs)).encode("ascii")


def open_serial(port, baud, reset_wait):
    import serial   # pyserial
    s = serial.Serial()
    s.port, s.baudrate, s.timeout, s.write_timeout = port, baud, 0, 0.05
    s.dtr = False   # opening a USB port normally pulses DTR, which RESETS the Mega
    s.rts = False
    s.open()
    time.sleep(reset_wait)
    s.reset_input_buffer()
    return s


def list_ports():
    from serial.tools import list_ports as lp
    ports = list(lp.comports())
    if not ports:
        print("no serial ports found -- is the Mega plugged in?")
    for p in ports:
        print("%-12s %s" % (p.device, p.description))


def run(args):
    rest = rest_line(args.rest_bar)
    udp = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    udp.bind((args.bind, args.udp_port))
    udp.setblocking(False)
    ser, next_open = None, 0.0
    pc, last_pc = None, -1e9
    to_mega = from_mega = rests = 0
    rx = b""
    shown_link = None
    next_rest = time.time()
    print("listening for the relay on UDP %d, %s (Ctrl+C to stop)" % (
        args.udp_port, ("Mega on %s" % args.port) if args.port else "no Mega: printing the H lines only"))
    try:
        while True:
            now = time.time()
            if args.port and ser is None and now >= next_open:          # (re)open the Mega
                next_open = now + 1.0
                try:
                    ser = open_serial(args.port, args.baud, args.reset_wait)
                    print("\nserial: %s open" % args.port)
                except Exception as e:
                    print("\nserial: cannot open %s (%s) -- retrying" % (args.port, e))

            # PC -> Mega
            while True:
                try:
                    data, addr = udp.recvfrom(512)
                except (BlockingIOError, InterruptedError):
                    break
                except OSError:      # Windows: ICMP "port unreachable" from an earlier send
                    break
                pc, last_pc = addr, now
                if not args.port:                    # print-only: every H line, as is
                    print(data.decode("ascii", "replace").strip())
                    to_mega += 1
                elif ser is not None:
                    try:
                        ser.write(data if data.endswith(b"\n") else data + b"\n")
                        to_mega += 1
                    except Exception as e:
                        print("\nserial: write failed (%s) -- reconnecting" % e)
                        ser = None

            # PC silent -> REST, ourselves
            if now - last_pc > args.timeout and now >= next_rest and ser is not None:
                next_rest = now + 0.05
                try:
                    ser.write(rest)
                    rests += 1
                except Exception as e:
                    print("\nserial: write failed (%s) -- reconnecting" % e)
                    ser = None

            # Mega -> PC
            if ser is not None:
                try:
                    n = ser.in_waiting
                    if n:
                        rx += ser.read(n)
                        while b"\n" in rx:
                            ln, rx = rx.split(b"\n", 1)
                            ln = ln.strip()
                            if ln:
                                from_mega += 1
                                if pc is not None:
                                    try:
                                        udp.sendto(ln + b"\n", pc)
                                    except OSError:
                                        pass
                                if not args.quiet:              # whatever the Mega sends, as is
                                    print(ln.decode("ascii", "replace"))
                        if len(rx) > 4096:
                            rx = b""
                except Exception as e:
                    print("\nserial: read failed (%s) -- reconnecting" % e)
                    ser = None

            # the relay's state: printed once, when it changes
            link = ("relay %s connected" % pc[0]) if now - last_pc <= args.timeout else (
                ("relay silent -> sending REST to the Mega" if args.port else "relay silent") if pc
                else "waiting for the relay")
            if link != shown_link:
                shown_link = link
                print("--- %s" % link)
            time.sleep(0.001)
    except KeyboardInterrupt:
        pass
    finally:
        if ser is not None:
            try:
                for _ in range(10):
                    ser.write(rest)
                    time.sleep(0.02)
                ser.close()
            except Exception:
                pass
        if args.port:
            print("\nstopped: %d lines to the Mega, %d lines from it, %d rest lines" % (to_mega, from_mega, rests))
        else:
            print("\nstopped: %d H lines received" % to_mega)


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--port", help="the Mega's serial port on this computer, e.g. COM5; "
                                   "leave out to only print the H lines")
    ap.add_argument("--baud", type=int, default=115200)
    ap.add_argument("--udp-port", type=int, default=PORT, help="UDP port the relay sends to")
    ap.add_argument("--bind", default="0.0.0.0")
    ap.add_argument("--timeout", type=float, default=0.2, help="relay silent this long -> send REST (s)")
    ap.add_argument("--rest-bar", type=float, default=1.0, help="dorsal pressure of the REST line (bar); keep = relay's --rest-bar")
    ap.add_argument("--reset-wait", type=float, default=2.0, help="wait after opening the port, in case the board reset (s)")
    ap.add_argument("--quiet", action="store_true", help="don't print the lines the Mega sends")
    ap.add_argument("--list", action="store_true", help="list serial ports and exit")
    args = ap.parse_args()
    if args.list:
        return list_ports()
    run(args)


if __name__ == "__main__":
    main()
