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

1. deconvolve and squash the capture as usual;
2. choose the capture, its preset and the recovered text: the open squashed
   stream or a squashed .t42 file of the same capture;
3. every reception that resembles its recovered row contributes its signal,
   character by character, to the pattern of the right character closest to
   it; every pattern moves towards the mean of what it collected. Each pass is
   a full deconvolution; a last one measures the result;
4. the patterns are saved next to the capture as `X.patterns`
   (`X.tbc` → `X.patterns`). Deconvolving `X.tbc` again uses them
   (Preferences → Use tape-trained patterns, on by default), in normal and
   advanced mode; the completion message says so.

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

## The recovered text matters

Training learns whatever the recovered text says. Errors that the squash
keeps in every page, such as a space read as `@` or `I` read as `J`, are
learned as if they were right: with labels from a squash without word
correction, letters still improved (84% → 95%) but spaces got worse with
every pass. Words made only of `@` are turned back into spaces before
training; for the rest, use the best recovered text available (a squash with
word correction).
