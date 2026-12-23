# MLSE decoders (deplo-trr fork)

**Check the patterns with two MLSE decoders** in the VBI capture and
deconvolution dialogs reads every Teletext line in three ways and lets them vote:

1. the pattern tables, better if trained on the tape;
2. the MLSE decoder of
   [Teletext Rescue](https://github.com/AssunaYuuki/teletext_rescue) by
   AssunaYuuki (GPL-3.0), ported to C#, whose channel model is learnt from the
   recording;
3. the MLSE decoder of TeletextRecoveReese 0.9.6, whose channel model is fitted
   to the single line and also has products of neighbouring bits.

A byte that both MLSE decoders read alike is kept; on any other the patterns
decide. The third reading is computed only when the first two differ.

**Decoding: MLSE (adaptive)**, from 0.9.6, uses the third decoder alone, on the
processor: the choice for a computer without a suitable graphics card.

## Why the three together

Share of characters read right in single receptions, against the closest row of
the recovered pages (80 seconds of each tape, patterns trained on it):

| tape | patterns | Teletext Rescue | 0.9.6 | before 0.9.6 (1, or 2 if confident) | vote |
| --- | --- | --- | --- | --- | --- |
| r4 | 98.97% | 57.10% | 97.73% | 97.72% | 98.73% |
| r4_2 | 98.09% | 71.56% | 96.30% | 97.55% | 98.03% |
| i1 | 98.49% | 93.61% | 97.28% | 97.38% | 98.53% |
| c5 | 99.64% | 98.53% | 99.72% | 99.18% | 99.81% |
| c5_2 | 99.75% | 99.49% | 99.87% | 99.67% | 99.91% |
| tmc | 99.22% | 98.45% | 99.54% | 99.02% | 99.71% |

With the bundled patterns 0.9.6 alone is far ahead of them (r4 97.5% against
85.8%, i1 97.5% against 83.9%); training on the tape reverses that on the worst
tapes. Row addresses gain most from the vote (r4_2 99.91% against 99.46%). A page
header lost to a wrong address put the rows of page 199 into 198 and 100 on r4,
r4_2 and i1; the vote removes those false subpages.

From start to end (one training pass, deconvolution, squash with every smart
option) on 60 seconds of each tape: tmc recovers 718 rows instead of 695, words
the dictionary does not know fall from 33.5% to 25.6% on r4_2, c5, c5_2 and i1
stay the same. Training and deconvolution take 3% to 25% longer.

The 0.9.6 decoder always writes valid Hamming and odd-parity bytes, even where it
is wrong: parity says nothing about its quality.

## How the Teletext Rescue decoder reads a line

The pattern tables of vhs-teletext judge each byte from one averaged level per
bit, against shapes learnt on other tapes. The MLSE decoder works on the line
itself, at eight samples per bit, three reads inside every bit (at 30%, 50% and
70% of it):

- a linear model of the channel (each read as a weighted sum of the bit and the
  three bits on each side, plus a constant) is fitted to the clock run-in and
  framing code, which are always the same, pulled towards the model learnt so
  far on the recording;
- the most likely sequence of bits under that model is found by Viterbi over
  the 128 combinations of seven bits;
- the model is fitted again on the whole packet just read, and the packet read
  again (twice); three start positions are tried and the best kept.

The model of the recording is learnt from the first lines, until more than
150 good packets (or 300 lines); with fewer than 30 the recording is left to
the patterns.

## Results before 0.9.6

These were measured when the Teletext Rescue reading replaced the patterns' one
wherever it was confident: address an exact Hamming code word, at most one text
byte failing parity, readable page number and subcode in a header.

c5_2 (a worn VHS: CANALE5, 1995): the MLSE was confident on 92.6% of the lines
(Teletext Rescue reported 91%). Single receptions now read `1995` and `9.30`
where the patterns read `1:95` and `:.30` in nearly every copy (1,048 of
56,433 receptions against 19). Against the pages Teletext Rescue built from the
same tape, the squash (smart vote, headers, words, without content grouping)
agrees on 98.0% of the characters, against 96.9% with the bundled patterns and
97.1% with patterns trained on the tape; dictionary-unknown words fell from
10.8% to 9.3% (Teletext Rescue: 9.6%).

On the other captures it was confident on 29% (r4, r4_2) to 86% (c5) of the
lines; dictionary-unknown words fell everywhere (c5 11.8% → 10.8%, i1 73.8% →
50.0%) and tmc kept 4,020 rows instead of 3,266.

The decoder runs on the processor, beside the OpenCL pattern matcher. At first
it was slow (c5_2 took 81 seconds instead of 33); it now samples only the clock
run-in to choose where a line starts and runs the Viterbi search with vector
instructions, 4.5 to 12 times faster per line with bit-identical results
(checked on r4, i1, tmc and r3). On tmc, on a busy computer, a deconvolution
takes 57 seconds with it or without it (68 to 78 before): the graphics card is
now what limits the speed. The soft candidates (.soft) of a
byte changed by the vote are left empty, since they belong to the patterns'
reading.
