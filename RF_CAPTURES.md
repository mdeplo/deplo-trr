# RF captures (deplo-trr fork)

The RF signal of a VHS tape, captured with a cx card or similar to a `.flac`
file, can be opened directly: **Open VBI capture**, drag and drop and **Train
tape patterns** accept it. Only the VBI lines are decoded, not the pictures, so
no `.tbc` is needed and the job takes a fraction of the time.

The lines are written next to the capture as `<capture>.rf.vbi`, about 36 KB
per field, and used again the next time unless the capture is newer. The
deconvolution dialog then opens on the preset that reads them, *VHS-decode
VBI-only TBC*; leave it selected.

## What is supported

- PAL VHS only: no NTSC, Betamax, S-VHS or other formats.
- Mono FLAC, 8 to 24 bits. Not `.ldf`, `.u8` or other raw files.
- Sample rates of 28.6 (cx card), 35.8, 40 and 20 MHz, recognised from the
  signal: the rate written in the FLAC file is ignored, as captures store a
  nominal one.

Pictures, sound and dropout marks are not produced: for the video itself use
vhs-decode as usual.

## How it works

1. The vertical sync of every field is looked for where the previous one
   predicts it. When it is not there (a jump, the end of a recording) the
   search starts again from that point.
2. A window of about 30 lines around it is demodulated with the filters of
   vhs-decode: RF band, FM demodulation, repair of lost cycles, de-emphasis.
   The rest of the field is never demodulated.
3. The sync and blanking levels are measured in the window, which tolerates
   recorders with other carrier frequencies.
4. Every line is aligned on its own sync pulse, as vhs-decode does, and written
   at 1135 samples, 16 lines per field (rows 6 to 21 of a `.tbc` field).

The capture is read in sections of eight seconds in parallel. Blank tape has no
fields and is skipped, while a full decoder outputs noise there.

## Results

Compared with the `.tbc` of the same captures, on a 16-thread computer:

| Capture | Fields (.tbc) | Fields (RF) | Time |
| --- | --- | --- | --- |
| good tape, 52 s | 2,601 | 2,569 | 10 s |
| good tape, 259 s | – | 12,876 | 26 s |
| ruined tape, 306 s | 15,298 | 15,300 | 34 s |
| ruined tape, 377 s | 18,854 | 18,853 | 27 s |

The fields missing from the first one are blank tape. The full decode of that
capture took 87 s. The recovered text is equivalent: on the second capture the
agreement with an independent recovery is 97.99% either way.

The code is in `TeletextRecoveReese.Core`: `FlacReader`, `VhsRfDemodulator` and
`VhsRfVbiExtractor`.
