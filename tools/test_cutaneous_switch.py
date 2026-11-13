#!/usr/bin/env python3
"""Checks for tools/cutaneous_switch.py.   python tools/test_cutaneous_switch.py"""
import sys

from cutaneous_switch import CutaneousSwitch

fails = []


def check(cond, msg):
    print(("ok    " if cond else "FAIL  ") + msg)
    if not cond:
        fails.append(msg)


sw = CutaneousSwitch(on_n=0.10, off_n=0.05, min_on_s=0.15, level=1.0)

# 1. Threshold and hysteresis.
check(not sw.update(1, 0.08, 0.00), "0.08 N (below the 0.10 N ON threshold) -> off")
check(sw.update(1, 0.12, 0.02), "0.12 N -> ON")
check(sw.update(1, 0.07, 0.30), "drops to 0.07 N (between OFF and ON thresholds) -> stays ON")
check(not sw.update(1, 0.04, 0.32), "below 0.05 N, after the minimum ON time -> off")
check(not sw.update(1, 0.08, 0.34), "back to 0.08 N -> stays off (needs > 0.10 N again)")

# 2. A short tap lasts at least min_on_s.
sw.reset()
sw.update(1, 0.5, 1.00)
check(sw.update(1, 0.0, 1.05), "tap released after 50 ms -> still ON (minimum 150 ms)")
check(sw.update(1, 0.0, 1.14), "... still ON at 140 ms")
check(not sw.update(1, 0.0, 1.16), "... off after 150 ms")

# 3. What goes into the H line.
sw.reset()
check(sw.pad(0, 1.8, 2.0) == (1.0, 0.0, 0.0), "ON -> pad slots (1.0, 0, 0): tilt not sent in on/off mode")
check(CutaneousSwitch(level=0.7).pad(0, 1.8, 0.0) == (0.7, 0.0, 0.0), "ON level is configurable")
check(sw.pad(1, 0.0, 2.0) == (0.0, 0.0, 0.0), "OFF -> zeros")

# 4. Fingers are independent; reset turns everything off at once.
sw.reset()
sw.update(0, 0.5, 3.0)
check(sw.on == [True, False], "thumb ON does not switch the index")
sw.reset()
check(sw.on == [False, False], "reset (Unity silent) -> both off immediately, minimum time ignored")

# 5. Bad input.
check(not CutaneousSwitch().update(0, float("nan"), 0.0), "NaN pad force -> off")
try:
    CutaneousSwitch(on_n=0.05, off_n=0.10)
    check(False, "OFF threshold above ON threshold is refused")
except ValueError:
    check(True, "OFF threshold above ON threshold is refused")

print("\n%s" % ("ALL PASSED" if not fails else "%d FAILED" % len(fails)))
sys.exit(1 if fails else 0)
