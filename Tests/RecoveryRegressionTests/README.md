Run the synthetic squash regressions with:

```sh
dotnet run --project Tests/RecoveryRegressionTests/RecoveryRegressionTests.csproj
```

The checks cover row-presence voting, rotating contents at identical addresses,
optional handling of nonzero subcodes, virtual-address collisions, parity noise,
partial receptions, header control flags, noisy outliers and cancellation. They do
not require an external test package or a captured broadcast.

Character-set checks also cover Polish mappings, ESC switching and row reset,
manual overrides, X/28 and M/29 precedence, Hamming errors, mosaics and squash
round trips with self-contained character-set designations.

Smart recovery checks (fork) cover the learned confusion vote on two-copy ties,
header rebuilding with recording segments and a clock jump, and grouping by
content: mixed and split subcodes, unreadable copies and rarely seen subpages.
Level 1.5 checks (fork) cover the filtered pattern tables, the deconvolution of a
double size waveform (OpenCL), the squash and the display of 0x0E and 0x0F.
Soft candidate checks (fork) cover the .soft format and its concatenation, the
calibration, the OpenCL top-3 matcher against an exhaustive search, and the
squash of subpages received twice or three times.
Tape training checks (fork) teach the patterns a synthetic systematic error
(OpenCL) and verify it is repaired without breaking other characters.
Word correction checks (fork) cover the Italian dictionary and the squash
correction of systematic misreadings and of spaces read as '@'.

Drop-detection checks cover single and repeated T42 addresses, unique subcodes,
padding, stream alignment, short reads, misleading extensions and VBI routing.

To also run the Eurotext capture regressions (three contents on page 100,
unchanged stable page 132), pass its local path as the first argument:

```sh
dotnet run --project Tests/RecoveryRegressionTests/RecoveryRegressionTests.csproj -- /path/to/eurotext.t42
```
