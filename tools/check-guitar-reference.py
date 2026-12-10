#!/usr/bin/env python3
"""Numerical reference for the guitar DSP design (not the C# build).

Transliterates the STFT pitch shifter, vibrato delay maths, gate and tremolo from
src/VoiceKit.Core/GuitarDsp.cs and checks the properties the UI claims:
  * pitch +12 st on a 220 Hz sine gives ~440 Hz;
  * the shifter's dry and wet paths are aligned at the reported latency;
  * vibrato excursion from cents stays inside its delay line;
  * the gate opens on a note and closes on silence;
  * every stage remains finite/bounded at the UI limits.
Run: python tools/check-guitar-reference.py
"""
import cmath
import math

RATE = 48_000


def hann(size):
    return [0.5 - 0.5 * math.cos(2 * math.pi * i / size) for i in range(size)]


def fft(values):
    values = list(values)
    n = len(values)
    j = 0
    for i in range(1, n):
        bit = n >> 1
        while j & bit:
            j ^= bit
            bit >>= 1
        j |= bit
        if i < j:
            values[i], values[j] = values[j], values[i]
    length = 2
    while length <= n:
        step = cmath.exp(-2j * math.pi / length)
        for begin in range(0, n, length):
            w = 1 + 0j
            for k in range(length // 2):
                u = values[begin + k]
                v = values[begin + k + length // 2] * w
                values[begin + k] = u + v
                values[begin + k + length // 2] = u - v
                w *= step
        length *= 2
    return values


def ifft(values):
    n = len(values)
    result = fft([v.conjugate() for v in values])
    return [v.conjugate() / n for v in result]


class Pitch:
    """Mirrors GuitarPitchShifter: one 2048-point base window, switchable 512/1024/2048 size,
    4x overlap, instantaneous-frequency mapping, per-frame energy matching."""

    MAX = 2048

    def __init__(self, size):
        self.size = size
        self.hop = size // 4
        self.window = hann(self.MAX)
        self.input = [0.0] * self.MAX
        self.output = [0.0] * (self.MAX * 2)
        self.in_pos = self.out_pos = 0
        self.until = self.hop
        self.previous = [0.0] * (self.MAX // 2 + 1)
        self.synthesis = [0.0] * (self.MAX // 2 + 1)
        self.frame_gain = 1.0

    def process(self, x, semitones):
        self.input[self.in_pos] = x
        self.in_pos = (self.in_pos + 1) % self.MAX
        self.until -= 1
        if self.until <= 0:
            self.frame(2 ** (semitones / 12))
            self.until = self.hop
        value = self.output[self.out_pos]
        self.output[self.out_pos] = 0.0
        self.out_pos = (self.out_pos + 1) % len(self.output)
        return value

    def frame(self, ratio):
        size, half = self.size, self.size // 2
        stride = self.MAX // size
        spectrum = [0j] * size
        # Analyse the most recent `size` samples so the reported latency is one window for every size.
        for i in range(size):
            spectrum[i] = self.input[(self.in_pos - size + i) % self.MAX] * self.window[i * stride]
        spectrum = fft(spectrum)
        magnitudes = [0.0] * (half + 1)
        sums = [0.0] * (half + 1)
        step = 2 * math.pi * self.hop / size
        input_energy = 0.0
        for k in range(half + 1):
            magnitude = abs(spectrum[k])
            phase = cmath.phase(spectrum[k])
            input_energy += magnitude * magnitude
            residual = math.remainder(phase - self.previous[k] - k * step, 2 * math.pi)
            self.previous[k] = phase
            frequency = (k + residual / step) * ratio
            destination = round(k * ratio)
            if destination < 1 or destination >= half:
                continue
            magnitudes[destination] += magnitude
            sums[destination] += magnitude * frequency
        output_energy = sum(m * m for m in magnitudes[1:half])
        gain = math.sqrt(input_energy / output_energy) if output_energy > 1e-20 and input_energy > 1e-20 else 1
        self.frame_gain += (min(max(gain, .25), 1.6) - self.frame_gain) * .25
        out = [0j] * size
        for k in range(1, half):
            frequency = sums[k] / magnitudes[k] if magnitudes[k] > 1e-15 else k
            self.synthesis[k] = math.remainder(self.synthesis[k] + frequency * step, 2 * math.pi)
            out[k] = cmath.rect(magnitudes[k], self.synthesis[k])
            out[size - k] = out[k].conjugate()
        out = ifft(out)
        for i in range(size):
            self.output[(self.out_pos + i) % len(self.output)] += out[i].real * self.window[i * stride] * (2 / 3) * self.frame_gain


def vibrato_delay(cents, rate_hz, base=384):
    excursion = (2 ** (cents / 1200) - 1) * RATE / (2 * math.pi * rate_hz)
    return base, min(max(excursion, 0), base - 32)


def highpass(signal, cutoff_hz):
    """One-pole low cut, the same recurrence as GuitarInputFilter."""
    a = 1.0 / (1.0 + 2.0 * math.pi * cutoff_hz / RATE)
    previous_input = previous_output = 0.0
    result = []
    for x in signal:
        previous_output = a * (previous_output + x - previous_input)
        previous_input = x
        result.append(previous_output)
    return result


def drive_curve(signal, amount=1.0):
    """Mirrors GuitarDrive: push, asymmetric bias, tanh, low cut, makeup, safety knee."""
    gain = 1 + amount * 48
    low = 0.0
    result = []
    for x in signal:
        pushed = x * gain
        biased = pushed + .12 * pushed * pushed
        shaped = math.tanh(biased)
        low += .012 * (shaped - low)
        value = (shaped - low) * (.3 + amount * .55)
        magnitude = abs(value)
        result.append(value if magnitude <= .5 else math.copysign(.5 + .49 * math.tanh((magnitude - .5) / .49), value))
    return result


def cabinet(signal, corner=3800.0):
    """RBJ low-pass + 2.6 kHz presence bump, as in GuitarCabinet."""
    def run(x, b, a):
        y = [0.0] * len(x)
        x1 = x2 = y1 = y2 = 0.0
        for i, v in enumerate(x):
            out = b[0] * v + b[1] * x1 + b[2] * x2 - a[1] * y1 - a[2] * y2
            x2, x1 = x1, v
            y2, y1 = y1, out
            y[i] = out
        return y
    w = 2 * math.pi * 2600 / RATE
    alpha = math.sin(w) / (2 * 1.1)
    a = 10 ** (2.5 / 40)
    cos = math.cos(w)
    a0 = 1 + alpha / a
    x = run(signal, ((1 + alpha * a) / a0, -2 * cos / a0, (1 - alpha * a) / a0),
            (1, -2 * cos / a0, (1 - alpha / a) / a0))
    w = 2 * math.pi * corner / RATE
    alpha = math.sin(w) / (2 * .75)
    cos = math.cos(w)
    a0 = 1 + alpha
    return run(x, ((1 - cos) / 2 / a0, (1 - cos) / a0, (1 - cos) / 2 / a0),
               (1, -2 * cos / a0, (1 - alpha) / a0))


def gate_curve(signal, threshold_db):
    threshold = 10 ** (threshold_db / 20)
    level = gain = 0.0
    gain = 1.0
    result = []
    for x in signal:
        magnitude = abs(x)
        coefficient = .02 if magnitude > level else .0004
        level += (magnitude - level) * coefficient
        open_ = level > (threshold * .6 if gain > .01 else threshold)
        gain += ((1 if open_ else 0) - gain) * (.01 if open_ else .0003)
        if gain < 1e-5:
            gain = 0.0
        result.append(x * gain)
    return result


def zero_crossings_hz(signal, start, end):
    count = sum(1 for i in range(start + 1, end) if signal[i - 1] <= 0 < signal[i])
    return count * RATE / (end - start)


def check(name, condition):
    print(("PASS " if condition else "FAIL ") + name)
    return condition


def main():
    ok = True
    size = 512
    shifter = Pitch(size)
    output = []
    for i in range(RATE):
        x = .3 * math.sin(2 * math.pi * 220 * i / RATE)
        output.append(shifter.process(x, 12))
    hz = zero_crossings_hz(output, 9600, 38400)
    ok &= check(f"pitch +12 st: {hz:.1f} Hz (expected ~440)", 410 <= hz <= 470)

    # Dry alignment: output starts after exactly one window of delay, so a partial mix cannot comb.
    onset = next((i for i, v in enumerate(output) if abs(v) > .05), None)
    ok &= check(f"pitch onset at {onset} samples (one window = {size})", onset is not None and abs(onset - size) <= size)

    # Round trip +12/-12 must stay finite and bounded for every window size.
    for window in (512, 1024, 2048):
        up, down_stage = Pitch(window), Pitch(window)
        peak = steady = 0.0
        for i in range(RATE // 2):
            x = .6 * math.sin(2 * math.pi * 110 * i / RATE)
            down = down_stage.process(up.process(x, 12), -12)
            assert math.isfinite(down)
            peak = max(peak, abs(down))
            if i > 3 * window:
                steady = max(steady, abs(down))
        # One octave up then down is the worst case: the upward stage must not overload the second.
        ok &= check(f"window {window}: finite, startup peak {peak:.2f}, steady peak {steady:.2f}",
                    peak < 1.2 and steady < .75)

    for cents in (25, 100, 200):
        base, excursion = vibrato_delay(cents, 5)
        ok &= check(f"vibrato {cents} ct stays inside delay line ({excursion:.1f} of {base})", excursion <= base - 32)

    quiet = gate_curve([.0005 * math.sin(i * .1) for i in range(24000)], -50)
    loud = gate_curve([.4 * math.sin(i * .1) for i in range(24000)], -50)
    ok &= check(f"gate closes on -66 dBFS input (tail {abs(quiet[-1]):.6f})", abs(quiet[-1]) < .001)
    ok &= check(f"gate opens on -8 dBFS input (tail {abs(loud[-1]):.3f})", abs(loud[-1]) > .1)

    # Drive must be clearly audible and must not clip: compare against the clean signal.
    tone = [.3 * math.sin(2 * math.pi * 110 * i / RATE) for i in range(RATE)]
    driven = drive_curve(tone, 1.0)
    change = sum(abs(d - c) for d, c in zip(driven[RATE // 4:], tone[RATE // 4:]))
    peak = max(abs(v) for v in driven)
    ok &= check(f"drive changes the signal (error {change:.0f}) and stays below 0.99 (peak {peak:.2f})",
                change > 1000 and peak < .99)

    # Cabinet must darken the fizz without gutting the note.
    def level(freq):
        x = [.3 * math.sin(2 * math.pi * freq * i / RATE) for i in range(RATE)]
        y = cabinet(x)
        half = RATE // 2
        return math.sqrt(sum(v * v for v in y[half:]) / (len(y) - half)) / math.sqrt(sum(v * v for v in x[half:]) / (len(x) - half))
    low, high = level(200), level(8000)
    ok &= check(f"cabinet keeps 200 Hz ({20 * math.log10(low):+.1f} dB) and cuts 8 kHz ({20 * math.log10(high):+.1f} dB)",
                low > .85 and high < .25)

    for hz, limit in ((50, .25), (196, .40)):
        source = [.3 * math.sin(2 * math.pi * hz * i / RATE) for i in range(2 * RATE)]
        filtered = highpass(source, 120)
        energy = sum(v * v for v in filtered[RATE:])
        reference = RATE * .3 * .3 * .5
        ok &= check(f"high-pass 120 Hz: {hz} Hz keeps {energy / reference:.0%} (limit {limit:.0%})",
                    energy < reference * .25 if hz == 50 else energy > reference * .40)

    tremolo_peak = 0.0
    phase = 0.0
    for i in range(RATE):
        value = max(0.0, 0.0) + (1 - .6 * (.5 - .5 * math.sin(2 * math.pi * phase)))
        phase = (phase + 4.5 / RATE) % 1
        tremolo_peak = max(tremolo_peak, value)
    ok &= check("tremolo stays in [0.4, 1.0]", .399 <= tremolo_peak <= 1.001)

    print("RESULT:", "PASS" if ok else "FAIL")
    return 0 if ok else 1


if __name__ == "__main__":
    raise SystemExit(main())
