# Third-party notices

## vhs-teletext pattern tables

TeletextRecoveReese includes the trained VHS, Betamax and Grundig 2x4
signal-pattern tables from Alistair Buxton's `vhs-teletext` project:

- `TeletextRecoveReese.Core/Assets/VbiPatterns/vhs/{full,parity,hamming}.dat`
- `TeletextRecoveReese.Core/Assets/VbiPatterns/betamax/{full,parity,hamming}.dat`
- `TeletextRecoveReese.Core/Assets/VbiPatterns/grundig_2x4/{full,parity,hamming}.dat`

The `observed_crifc` reference waveform from `teletext/vbi/config.py` is also
included in `TeletextRecoveReese.Core/VbiPatternResources.cs` for signal
alignment.

The OpenCL correlation and staged minimum-reduction design in
`TeletextRecoveReese.Core/OpenClVhsPatternMatcher.cs` is adapted from
`teletext/vbi/patternopencl.py`, copyright © 2023 Dr. David Alan Gilbert,
which is based on Alistair Buxton's CUDA implementation.

Source: <https://github.com/ali1234/vhs-teletext>

Source revision: `f470629a3d5d3b0a577153832505e187beeb7204`

Copyright © 2016 Alistair Buxton and vhs-teletext contributors.

These files are distributed under the GNU General Public License, version 3
or, at your option, any later version. TeletextRecoveReese is distributed under
the GNU General Public License, version 3. See `LICENSE` in the repository root.

## Linux cx231xx and cx25840 drivers

The usermode August VGB100 driver in `TeletextRecoveReese.Core/Vgb100/` is
ported from the Linux kernel `cx231xx` USB bridge driver
(`drivers/media/usb/cx231xx`) and the `cx25840` A/V decoder driver
(`drivers/media/i2c/cx25840`), including the August VGB100 board profile.

Copyright © 2008 Srinivasa Deevi, Conexant Systems Inc., Mauro Carvalho
Chehab, Hans Verkuil and the Linux kernel contributors.

These sources are distributed under the GNU General Public License, version 2
or, at your option, any later version, which permits their use under version 3.

## libusb

Release packages for Windows and macOS include the `libusb-1.0` shared library,
used unmodified by the usermode VGB100 driver.

Source: <https://github.com/libusb/libusb>

libusb is distributed under the GNU Lesser General Public License, version 2.1
or, at your option, any later version.

## wordfreq word frequencies (deplo-trr fork)

`TeletextRecoveReese.Core/Assets/Words/words.tsv.gz` lists Italian and English
word frequencies (Zipf scale) exported from wordfreq 3.1.1 by Robyn Speer and
contributors, used by the word correction of the smart squash.

Source: <https://github.com/rspeer/wordfreq>

The wordfreq data is distributed under the Creative Commons
Attribution-ShareAlike 4.0 International license
(<https://creativecommons.org/licenses/by-sa/4.0/>); this derived list is
distributed under the same license. wordfreq builds on data from Wikipedia,
subtitles (OpenSubtitles, SUBTLEX), news, books (Google Books Ngrams), web text
(OSCAR), Twitter and Reddit, as described in its documentation.

## deplo-text smart squash

The word correction (`SmartWordCorrector`, `SmartLanguage`) and the list of
manual corrections `TeletextRecoveReese.Core/Assets/Words/overrides_it.tsv` are
ported from the smart squash of deplo-text, a fork of Alistair Buxton's
vhs-teletext, distributed under the GNU General Public License, version 3.

## Teletext Rescue MLSE decoder

The MLSE decoder (`TeletextRecoveReese.Core/TeletextMlse.cs`) is ported from
Teletext Rescue by AssunaYuuki (`cpp/src/legacy/src/mlse.cpp` and
`decode_vbi.cpp`), <https://github.com/AssunaYuuki/teletext_rescue>,
Copyright (c) 2026 AssunaYuuki, distributed under the GNU General Public
License, version 3.

## vhs-decode

The RF filters, the FM demodulation and the alignment of the lines on their sync
pulses (`TeletextRecoveReese.Core/VhsRfDemodulator.cs` and
`VhsRfVbiExtractor.cs`) are ported from vhs-decode by oyvindln and
contributors, based on ld-decode by Chad Page and contributors,
<https://github.com/oyvindln/vhs-decode>, distributed under the GNU General
Public License, version 3.
