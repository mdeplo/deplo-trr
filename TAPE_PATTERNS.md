# Tape-trained deconvolution patterns (deplo-trr fork)

The deconvolution recognises every character by comparing the signal with
patterns: the average waveform of each character in each context of
neighbouring bits. The bundled patterns were trained by vhs-teletext on other
tapes and recorders. On a given tape some characters are then misread the
same way in every reception, and no squash can repair an error that every
copy shares. On one capture, with hundreds of receptions per page, the
recovered text still read `S_TT_TJT_LI` and `paoinb` for `SOTTOTITOLI` and
`pagina`.

**File → Open VBI capture → Train tape patterns** trains the patterns on the
capture itself:

1. only to train on a text of your own, deconvolve and squash the capture first;
2. choose the capture, its preset and the recovered text. By default
   deplo-trr recovers it itself at every pass: it deconvolves the capture with
   the current patterns, squashes it (smart vote, content grouping, word
   correction) and trains the bundled patterns on the result, so every pass
   learns from a better text. The open squashed stream or a squashed .t42
   file of the same capture can be used instead;
3. every reception that resembles its recovered row contributes its signal,
   character by character, to the pattern of the right character closest to
   it; every pattern moves towards the mean of what it collected. Each pass is
   a full deconvolution; a last one measures the result;
4. the patterns are saved next to the capture as `X.patterns`
   (`X.tbc` → `X.patterns`), and the deconvolution of the capture is offered
   right away, with the preset and settings just chosen. Deconvolving `X.tbc` again uses them
   (Preferences → Use tape-trained patterns, on by default), in normal and
   advanced mode; the completion message says so.

Training always uses the [MLSE decoders](MLSE.md), even when it is off for the
deconvolution: rows are recovered better, and so the patterns learn from a
better text. See "Training and the MLSE decoder" below.

Only the patterns of displayable characters are trained; characters that do
not occur in the capture keep their bundled patterns. Level 1.5 mode, soft
candidates and the tape format setting work as before on top of them.

## Results

On the r4 capture (a Rete 4 test service, a few pages received hundreds of
times), single receptions decoded right, measured on the half of the capture
not used for training, with labels from a dictionary-corrected squash:

| patterns | characters | letters |
|---|---|---|
| bundled VHS (vhs-teletext) | 87.3% | 83.9% |
| bundled VHS (RF tap) | 84.1% | 76.0% |
| bundled VHS (composite) | 86.5% | 77.3% |
| trained on the tape, 2 passes | **97.7%** | **97.4%** |

With the whole capture, characters read as recovered went from 92.0% to
98.5% of the labelled rows.

Training on the recovery of deplo-trr itself, starting from the bundled VHS
patterns, reached 97.1% after one pass and 97.3% after three, on the same
held-out half: no external tool is needed. The automatic mode always starts
from the vhs-teletext patterns for the VHS formats (vhs, RF tap, composite):
the trained table replaces them anyway, and only the first recovered text
depends on them.

On the c5 capture (Canale 5: hundreds of pages, many of them graphics),
training raised the characters decoded right from 92.3% to 98.0%, every class
improving: letters 89.7% → 96.5%, control codes 89.1% → 98.7%, mosaics 97.4% →
99.7%, spaces 99.5% → 99.8%. Rows are matched to the recovered text only on
the columns where either has a character, and a character read as a space
never trains a letter: before that, different but mostly blank rows matched,
letters learned the shape of spaces and c5 fell to 85.8%.

## Summary over six captures

Automatic training (deplo-trr only, user's RF tap setting, 2 passes), characters
of single receptions decoded right on a held-out half, against the deplo-text
smart squash:

| capture | bundled | trained on itself |
|---|---|---|
| r4 (Rete 4) | 87.3% | 97.0% |
| r4_2 (Rete 4, another recording) | 84.2% | 97.0% |
| i1 (Italia 1, short) | 84.6% | 93.4% |
| c5 (Canale 5, many graphics pages) | 92.2% | 98.1% |
| c5_2 (Canale 5 with parts of Rai 1) | 93.7% | 95.1% |
| tmc (Telemontecarlo) | 93.1% | 96.6% |

Patterns trained on another capture help much less, even from the same channel
and recorder: on r4, the r4_2 patterns gave 90.3% against 97.2% for its own;
patterns trained on several captures together, or used as a starting point,
were also worse than training on the capture alone. Every capture is trained
on itself.

Recordings with more than one channel: the automatic mode recovers every
page, without the service-header filter of the squash dialog. With the filter
the other channel's pages were dropped, and on c5_2 (Canale 5 with parts of
Rai 1) only 5,631 of 49,961 rows could teach; without it 46,275 do, and the
characters right went from 93.7% to 95.1%. The same applies to the squash
itself: on a mixed recording, uncheck "Require service-name header match" or
the pages of the less frequent channel are lost.

## Training and the MLSE decoder

The whole of c5_2 (56,000 packets), squashed and compared with the pages
Teletext Rescue built from the same tape:

| patterns | deconvolution | agreement | `1:95` for `1995` |
|---|---|---|---|
| bundled | MLSE | 97.99% | 2 |
| trained with MLSE | patterns only | 97.99% | 0 |
| trained with MLSE | MLSE | 97.99% | 0 |
| trained without MLSE | patterns only | 97.40% | 76 |
| trained without MLSE | MLSE | 97.99% | 1 |

Files trained before this change may have been trained without it: train the
capture again, or keep the MLSE decoder on when deconvolving.

## The last pass is the next deconvolution

After the training passes the capture is read once more to measure the final
patterns. That is exactly the deconvolution offered at the end, so its packets
(and soft candidates) are kept and opened at once instead of reading the capture
again. This needs the same settings: the MLSE decoders on, tape-trained patterns
in use and no advanced mode; otherwise the capture is deconvolved as usual.

## The recovered text matters

Training learns whatever the recovered text says. Errors that the squash
keeps in every page, such as a space read as `@` or `I` read as `J`, are
learned as if they were right: with labels from a squash without word
correction, letters still improved (84% → 95%) but spaces got worse with
every pass. That is why the automatic mode squashes with word correction
(see [WORD_CORRECTION.md](WORD_CORRECTION.md)); words made only of `@` are
also turned back into spaces before training, and so is every `@` that
cannot be an Italian word-final `é` (after a lowercase letter, before a
non-letter): on r4_2 the squash kept 62 of them on often repeated rows,
training read twice as many spaces as `@`, and the characters right reached
89.6% instead of 97.0%. Starting from badly
fitting patterns makes the first recovered text worse: on r4, starting from
the RF tap patterns, training reached 83.9% instead of 96.9%.
