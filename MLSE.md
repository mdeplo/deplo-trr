# MLSE decoder (deplo-trr fork)

**MLSE decoder (Teletext Rescue)** in the VBI capture and deconvolution dialogs
reads every Teletext line a second time with the MLSE decoder of
[Teletext Rescue](https://github.com/AssunaYuuki/teletext_rescue) by
AssunaYuuki (GPL-3.0), ported to C#. Where its reading is confident it replaces
the one of the pattern tables.

## How it reads a line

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
the patterns. A reading is confident, and replaces the patterns' one, when its
address is an exact Hamming code word, at most one text byte fails parity and
a header's page number and subcode are readable.

## Results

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
line read by the MLSE are left empty, since they belong to the patterns'
reading; tape-trained patterns still read the lines the MLSE is not confident
about.
