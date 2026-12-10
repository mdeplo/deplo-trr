# Soft deconvolution candidates (deplo-trr fork)

The deconvolution compares every character of the VBI signal with every
pattern and normally keeps only the closest one. On bad tapes the right
character is often a close second: on a real VHS capture, when the first
candidate was wrong, the truth was the second in 71% of cases and the third in
15%. A **.soft** file keeps the second and third candidates of every
displayable character, next to the .t42 it belongs to.

## Compatibility with deplo-text

The format is the one of the deplo-text fork of vhs-teletext
(`teletext deconvolve --soft FILE`): gzip, a 16-byte `T42SOFT1` header, then for
every packet of the .t42, 42 × 4 bytes (second candidate, third candidate and
their relative distance margins). Soft files can be concatenated like their .t42
files. Files go both ways:

- a capture deconvolved by deplo-trr can be squashed by deplo-text
  (`teletext squash --smart --soft X.soft`);
- a capture deconvolved by deplo-text is used by deplo-trr when the soft file
  has the same name as the .t42 with the `.soft` extension
  (`X.nosquash.t42` → `X.nosquash.soft`).

## Deconvolution

With **Preferences → Write soft candidates** (on by default), deconvolving a
VBI file in deplo-trr also writes `X.soft` next to the saved `X.t42`. The
candidates come from an OpenCL kernel that keeps the three closest distinct
values for every character; the first one is always the character the standard
deconvolution writes, so the .t42 is unchanged. deplo-text computes them on the
CPU only.

Live capture does not write soft candidates.

## Squash

When the open broadcast has a matching .soft file (same number of packets),
the squash dialog offers **Use soft deconvolution candidates**, with "Decide
uncertain characters with errors learned from the tape".

The candidates are used only where they were measured to help: subpages
received at most twice, at positions where the receptions disagree. There they
are added, with a small weight, to the learned confusion model. Measured on
the 16.37 capture, keeping 2 receptions of every subpage and comparing with
the smart squash of all receptions (subpages received at least 4 times):

| receptions kept | learned confusions | with soft candidates |
|---|---|---|
| 2 | 16.00% characters wrong (letters 23.73%) | **10.80%** (letters **15.20%**) |
| 3 | 6.64% | 6.64% (not used) |
| 5 | 3.30% | 3.30% (not used) |

With three or more receptions the majority is more reliable than the
candidates, so they are not used. The deplo-text rule (candidates replace the
model everywhere receptions disagree, then its dictionary correction fixes
words) made results worse here, without a dictionary to repair its choices.
