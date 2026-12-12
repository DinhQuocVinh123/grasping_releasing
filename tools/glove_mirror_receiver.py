#!/usr/bin/env python3
"""
Receive the relay's rows on ANOTHER PC (glove_serial_bridge.py --mirror <this PC>).

    relay PC --UDP 5020, one text row per packet, 50 per second--> this PC

Each packet is one row of the relay's CSV log, same columns as --log run.csv:
    t,seq,fresh,len_source,thP,...,thBar,thBranch,ixP,...,ixBar,ixBranch,cut_mode,thCut,ixCut
The column header arrives first and again once a second; "STOP" when the relay quits.

The columns a motor program usually needs:
    thBar, ixBar   target pressure of the dorsal actuator (bar; the relay's --rest-bar = no force)
    thCut, ixCut   fingertip module ON (1) / OFF (0)
    thF_N, ixF_N   wanted dorsal force (N)
    fresh          1 = Unity is sending, 0 = Unity silent (the row then already carries rest values)
    megaTh_bar, megaIx_bar        pressure MEASURED on the glove, as the Mega reports it ("nan" = unknown)
    megaTgtTh_bar, megaTgtIx_bar  the target the Mega holds; mega_age_s = age of that report
                                  (all five empty "" until the Mega has sent its first report)

SAFETY: rest the motors yourself when no row has come for a while (link.alive() below
turns false after --timeout, default 0.2 s) or after STOP -- a lost Wi-Fi packet stream
looks exactly like "nothing new", not like "go to rest".

Use it from your own motor code:
    from glove_mirror_receiver import MirrorLink
    link = MirrorLink()                    # listens on UDP 5020
    while True:
        row = link.poll()                  # newest row as a dict of floats/strings, or None
        if link.alive() and row:
            drive(row["thBar"], row["ixBar"], row["thCut"], row["ixCut"])
        else:
            rest()

Or run it alone to watch the numbers (and optionally save them):
    python glove_mirror_receiver.py
    python glove_mirror_receiver.py --log received.csv
Windows asks once to allow Python through the firewall: allow it (private networks),
otherwise nothing arrives.
"""
import argparse
import socket
import time

PORT = 5020


def _value(text):
    try:
        return float(text)
    except ValueError:
        return text            # "unity", "onoff", branch names, "" for a missing value


class MirrorLink:
    def __init__(self, port=PORT, bind="0.0.0.0", timeout=0.2):
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.sock.bind((bind, port))
        self.sock.setblocking(False)
        self.timeout = timeout
        self.columns = None      # from the header packet
        self.row = None          # newest row (dict)
        self.new_texts = []      # rows (str) received by the last poll()
        self.last_rx = -1e9
        self.stopped = False
        self.sender = None
        self.rows = 0

    def poll(self):
        """Read everything waiting; return the newest row (dict) or None if none yet.
        self.new_texts holds every row that arrived in this call (for logging)."""
        self.new_texts = []
        while True:
            try:
                data, addr = self.sock.recvfrom(2048)
            except (BlockingIOError, InterruptedError):
                break
            except OSError:      # Windows: ICMP "port unreachable" from an earlier send; ignore
                break
            text = data.decode("ascii", "replace").strip()
            self.sender = addr[0]
            if text == "STOP":
                self.stopped = True
                continue
            if text.startswith("t,"):
                self.columns = text.split(",")
                continue
            if self.columns is None:
                continue         # header not seen yet (comes within a second)
            parts = text.split(",")
            if len(parts) != len(self.columns):
                continue
            self.row = {k: _value(v) for k, v in zip(self.columns, parts)}
            self.new_texts.append(text)
            self.last_rx = time.time()
            self.stopped = False
            self.rows += 1
        return self.row

    def alive(self):
        """True while rows keep coming (newer than timeout) and the relay has not said STOP."""
        return not self.stopped and time.time() - self.last_rx < self.timeout


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--port", type=int, default=PORT)
    ap.add_argument("--timeout", type=float, default=0.2, help="no row this long -> not alive (s)")
    ap.add_argument("--log", help="save every received row to this CSV")
    args = ap.parse_args()

    link = MirrorLink(args.port, timeout=args.timeout)
    print("listening on UDP %d for glove_serial_bridge.py --mirror (Ctrl+C to stop)" % args.port)
    log, header_written = (open(args.log, "w") if args.log else None), False
    next_print = 0.0
    try:
        while True:
            row = link.poll()
            if log and link.columns and not header_written:
                log.write(",".join(link.columns) + "\n")
                header_written = True
            if log and header_written:
                for text in link.new_texts:
                    log.write(text + "\n")
            now = time.time()
            if now >= next_print:
                next_print = now + 0.5
                if log:
                    log.flush()      # closing the window must not lose the last rows
                if row is None:
                    state = "waiting for the relay" if link.columns is None else "header only, no rows yet"
                    print("\r[%s]%s" % (state, " " * 60), end="", flush=True)
                else:
                    state = "STOP" if link.stopped else ("live" if link.alive() else "SILENT -> rest motors")
                    meas = ""
                    if isinstance(row.get("megaTh_bar"), float):
                        meas = " | measured TH %.2f IX %.2f bar" % (row["megaTh_bar"], row["megaIx_bar"])
                    print("\r[%s from %s] seq %d | thumb %.2f bar cut %d | index %.2f bar cut %d%s | %d rows   " % (
                        state, link.sender, row["seq"], row["thBar"], row["thCut"], row["ixBar"], row["ixCut"],
                        meas, link.rows), end="", flush=True)
            time.sleep(0.002)
    except KeyboardInterrupt:
        pass
    finally:
        if log:
            log.close()
        print("\nstopped: %d rows received" % link.rows)


if __name__ == "__main__":
    main()
