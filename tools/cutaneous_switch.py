#!/usr/bin/env python3
"""
Fingertip (cutaneous) module as an ON / OFF switch.

Unity sends the pad force P per finger (N, GloveForceEsp32Output). For now the fingertip
module is not force-controlled: it is either pressing or not. This turns P into that
decision, per finger:

  OFF -> ON   when P rises above on_n           (a real touch, not grazing noise)
  ON  -> OFF  when P falls below off_n          (on_n > off_n: hysteresis, no chatter at
              AND it has been ON for min_on_s    the edge of a contact; a short tap still
                                                 lasts long enough for the pump to move)
  Unity silent / relay stopping -> OFF at once (reset()).

What the relay then sends in the H line's pad slots (P, U, V):
  ON  -> (level, 0, 0)     level = 1.0 by default
  OFF -> (0, 0, 0)
so the Arduino only has to read "P > 0.5 = press". Tilt (U, V) is not used in this mode.

    python cutaneous_switch.py        # prints a short trace, as a self-check
"""
import math


class CutaneousSwitch:
    def __init__(self, on_n=0.10, off_n=0.05, min_on_s=0.15, level=1.0):
        if not off_n < on_n:
            raise ValueError("off_n (%g) must be below on_n (%g)" % (off_n, on_n))
        self.on_n, self.off_n, self.min_on_s, self.level = on_n, off_n, min_on_s, level
        self.on = [False, False]
        self._t_on = [0.0, 0.0]

    def update(self, finger, pad_n, now):
        """One finger, one update. pad_n = Unity's pad force P (N). Returns True when ON."""
        p = pad_n if isinstance(pad_n, (int, float)) and math.isfinite(pad_n) else 0.0
        if not self.on[finger]:
            if p > self.on_n:
                self.on[finger], self._t_on[finger] = True, now
        elif p < self.off_n and now - self._t_on[finger] >= self.min_on_s:
            self.on[finger] = False
        return self.on[finger]

    def pad(self, finger, pad_n, now):
        """(P, U, V) to send for this finger: (level, 0, 0) when ON, zeros when OFF."""
        return (self.level, 0.0, 0.0) if self.update(finger, pad_n, now) else (0.0, 0.0, 0.0)

    def reset(self):
        self.on = [False, False]


if __name__ == "__main__":
    sw = CutaneousSwitch()
    print("on above %.2f N, off below %.2f N, at least %.2f s on" % (sw.on_n, sw.off_n, sw.min_on_s))
    for t, p in [(0.00, 0.00), (0.02, 0.08), (0.04, 0.12), (0.06, 0.07), (0.08, 0.02), (0.20, 0.02), (0.22, 0.30)]:
        print("t %.2f s  P %.2f N -> %s" % (t, p, "ON" if sw.update(1, p, t) else "off"))
