#!/usr/bin/env python3
"""Сравнивает записи "чисто / bypass / эффекты" и ищет механические причины хрипа.

Использование:  python3 tools/analyze-crackle.py diagnostics/*.ogg
Нужны: numpy, scipy, soundfile (libsndfile читает ogg/vorbis/opus/wav/flac).
"""
import sys, math
import numpy as np
import soundfile as sf

SR_TARGET = 48000

def load(path):
    x, sr = sf.read(path, always_2d=True)
    info = sf.info(path)
    print(f"\n{path}: {info.samplerate} Hz, {info.channels} ch, {info.subtype}, {info.frames/info.samplerate:.2f} s")
    if info.samplerate < 32000:
        print("  !! sample rate below 32 kHz: everything above Nyquist is gone and the codec adds its own")
        print("     artefacts. Re-record at 48 kHz (Windows Voice Recorder / Audacity), and send the file")
        print("     as a document, not as a Telegram voice message (voice messages are re-encoded).")
    x = x.mean(axis=1).astype(np.float64)
    if sr != SR_TARGET:
        from math import gcd
        from scipy.signal import resample_poly
        g = gcd(sr, SR_TARGET)
        x = resample_poly(x, SR_TARGET // g, sr // g)
    return x

def lpc_residual(x, order=16):
    """Остаток предсказания по LPC: щелчки и разрывы дают всплески, музыку модель предсказывает."""
    n = len(x)
    step = max(1, n // 200000)
    ac = np.zeros(order + 1)
    for k in range(order + 1):
        ac[k] = np.dot(x[:n - k:step], x[k::step][:len(x[:n - k:step])])
    ac[0] *= 1.0001
    # Левинсон-Дурбин
    a = np.zeros(order + 1); a[0] = 1.0; e = ac[0]
    for i in range(1, order + 1):
        acc = ac[i] + np.dot(a[1:i], ac[i - 1:0:-1])
        k = -acc / e
        a[1:i + 1] = a[1:i + 1] + k * a[i - 1::-1][:i]
        e *= 1 - k * k
        if e <= 0:
            break
    r = x.copy()
    for i in range(1, order + 1):
        r[i:] += a[i] * x[:-i]
    return r


def db(v):
    return 20 * math.log10(max(v, 1e-12))

def report(name, x):
    print(f"\n=== {name}  ({len(x)/SR_TARGET:.2f} s, {len(x)} samples)")
    peak = np.max(np.abs(x)); rms = np.sqrt(np.mean(x**2))
    print(f"  peak {db(peak):+.1f} dBFS   rms {db(rms):+.1f} dBFS   crest {db(peak/rms):.1f} dB   DC {np.mean(x):+.5f}")
    if peak > 1.0:
        print("  !! пик выше 0 dBFS: файл уже клиппирован при записи или перекодирован; считаем")
        print("     это верхней оценкой, а не точным уровнем.")
    # 1. Клиппинг и «прилипание» к потолку.
    hot = np.sum(np.abs(x) >= 0.985)
    print(f"  samples at ceiling (>=.985): {hot}")
    # 2. Разрывы: скачки первой разности относительно локального масштаба.
    d = np.diff(x)
    scale = np.percentile(np.abs(d), 99) + 1e-12
    spikes = np.where(np.abs(d) > 12 * scale)[0]
    print(f"  step outliers (>12x p99 of |dx|): {len(spikes)}", end="")
    if len(spikes) > 1:
        gaps = np.diff(spikes) / SR_TARGET * 1000
        gaps = gaps[gaps > 0]
        print(f", median gap {np.median(gaps):.2f} ms" if len(gaps) else "")
        # Периодичность намекает на буфер/блочный артефакт.
        if len(gaps) > 8:
            for period in (2.5, 5, 10, 20, 21.3, 42.7):
                hits = np.sum(np.abs(gaps - period) < period * 0.15)
                if hits > len(gaps) * 0.4:
                    print(f"    ... {hits}/{len(gaps)} of them ~{period} ms apart")
    else:
        print()
    # 3. Треск: остаток линейного предсказания. Музыка предсказуема на 16 отсчётах вперёд,
    #    а щелчок, срыв или ступенька - нет. Считаем остаток, сравниваем с локальной медианой.
    from scipy.ndimage import median_filter
    r = lpc_residual(x, order=16)
    w = int(0.002 * SR_TARGET)
    env = np.sqrt(np.convolve(r * r, np.ones(w) / w, mode="same") + 1e-20)
    base = median_filter(env, size=int(0.20 * SR_TARGET) | 1, mode="nearest") + 1e-9
    ratio = env / base
    hits = ratio > 8
    events = 0
    times = []
    i = 0
    while i < len(hits):
        if hits[i]:
            j = i
            while j < len(hits) and hits[j]:
                j += 1
            duration_ms = (j - i) / SR_TARGET * 1000
            if duration_ms < 8:          # треск короткий; долгий "всплеск" - это просто нота
                events += 1
                times.append(i / SR_TARGET)
            i = j
        else:
            i += 1
    print(f"  crackle events (LPC residual spike <8 ms): {events}", end="")
    if len(times) > 4:
        gaps = np.diff(times) * 1000
        print(f", {len(times)} total, gaps around {np.median(gaps):.0f} ms")
        for period in (2.5, 5, 10, 20, 21.3, 42.7):
            near = np.sum(np.abs(gaps - period) < period * 0.20)
            if near > len(gaps) * 0.5:
                print(f"    ... {near}/{len(gaps)} gaps are ~{period} ms: block/periodic artefact, not the mic")
    else:
        print()
    diagnose_clipping(x)
    # 4. Спектр: где энергия и насколько она «гладкая».
    n = 1 << 15
    f = np.fft.rfftfreq(n, 1 / SR_TARGET)
    acc = np.zeros_like(f)
    count = 0
    for start in range(0, len(x) - n, n // 2):
        seg = x[start:start+n] * np.hanning(n)
        acc += np.abs(np.fft.rfft(seg))**2
        count += 1
    p = acc / max(count, 1)
    bands = [(20, 80), (80, 200), (200, 800), (800, 3000), (3000, 8000), (8000, 16000), (16000, 24000)]
    total = p[(f >= 20) & (f < 24000)].sum() + 1e-20
    print("  band share: " + "  ".join(
        f"{lo}-{hi}:{10*math.log10((p[(f>=lo)&(f<hi)].sum()+1e-20)/total + 1e-20):+.0f}dB" for lo, hi in bands))
    hf = p[(f >= 6000) & (f < 16000)]
    flat = float(np.exp(np.mean(np.log(hf + 1e-20))) / (np.mean(hf) + 1e-20))
    print(f"  HF flatness 6-16k: {flat:.3f}   (1.0 = ровный шум, <0.2 = тональный)")
    top = p[f > 18000].sum() / (p[f > 1000].sum() + 1e-20)
    print(f"  energy above 18 kHz: {10*math.log10(top + 1e-20):+.0f} dB rel. to >1 kHz"
          "   (codec cutoff or aliasing shows up here)")
    return p, f

def compare(a, b, fa, fb, na, nb):
    # Разница спектров: что именно добавила обработка.
    lo = max(fa.min(), fb.min())
    mask = fa >= 20
    pa, pb = a[mask], b[mask]
    fa_, fb_ = fa[mask], fb[mask]
    grid = np.unique(np.round(np.geomspace(20, 20000, 60)))
    def at(p, f, hz):
        i = np.argmin(np.abs(f - hz)); return 10*math.log10(p[i] + 1e-20)
    print(f"\n=== {nb} vs {na}: added energy per band")
    for hz in (50, 100, 200, 500, 1000, 2000, 3000, 4000, 6000, 8000, 10000, 12000, 14000, 16000, 18000):
        d = at(pb, fb_, hz) - at(pa, fa_, hz)
        bar = "#" * min(int(abs(d)), 40)
        print(f"  {hz:5d} Hz  {d:+6.1f} dB  {bar}")

def diagnose_clipping(x):
    """Потолок и атаки лимитера: главный источник "хруста" на громком входе."""
    a = np.abs(x)
    print(f"  выше 0.92 (начало мягкого колена): {np.sum(a >= .92)} samples"
          f" ({100*np.mean(a >= .92):.3f}%)")
    # Сколько времени сигнал провёл в колене и сколько раз лимитер входил в атаку.
    gain, attacks, in_knee = 1.0, 0, 0
    for v in a:
        t = .92 / v if v > .92 else 1.0
        if t < gain:
            attacks += 1
        gain += (t - gain) * (.5 if t < gain else .0008)
        if v * gain > .999:
            in_knee += 1
    print(f"  атак лимитера: {attacks}, сэмплов на жёстком потолке: {in_knee}")
    if np.max(a) > 0.85:
        print("  !! вход слишком громкий: включите AGC/усиление Windows 0-10% или уменьшите")
        print("     MicGain/OutputGain, пока пик не опустится к -12..-6 dBFS (IN на панели)")


def main(paths):
    data = [(p.rsplit('/', 1)[-1], load(p)) for p in paths]
    specs = {name: report(name, x) for name, x in data}
    # Порядок: чистый -> bypass -> эффекты. Сравниваем каждый следующий с первым.
    if len(data) >= 2:
        (n0, _), (n1, _) = data[0], data[1]
        compare(specs[n0][0], specs[n1][0], specs[n0][1], specs[n1][1], n0, n1)
    if len(data) >= 3:
        (n0, _), (n2, _) = data[0], data[2]
        compare(specs[n0][0], specs[n2][0], specs[n0][1], specs[n2][1], n0, n2)

if __name__ == "__main__":
    if len(sys.argv) < 2:
        sys.exit(__doc__)
    main(sys.argv[1:])
