# Separating the broadcasters of a tape (deplo-trr fork)

A tape often holds pieces of several channels. The squash keeps the pages of up
to four services ([SMART_RECOVERY.md](SMART_RECOVERY.md)), but in one stream pages
with the same number end up together, as if they were subpages of one rotation.
On c5_2 (4 minutes of CANALE5, then 10 seconds of TELEVIDEO) the two services
share pages 100 to 103.

## Use

When **Create squashed stream** is chosen on a recording with more than one
service, the dialog starts with the list of what was found:

```
Services in the recording
[x] CANALE5  Sab 19 Ago      21:56:16 - 22:00:24    23 pages
[x] TELEVIDEO  Sa 19 Ago                           194 pages
    [x] 22:29:37 - 22:29:51                        130 pages
    [x] 22:29:45 - 22:29:56                         70 pages
(o) One squash for each service   ( ) One squash with the chosen services
```

A service interrupted and resumed shows its pieces, which can be left out one by
one. Stretches where no name can be read are listed as "Unrecognised", unticked.
With a single service there is no list and the squash is the same as before, byte
by byte.

- **One squash for each service** opens the first in the squash pane and saves
  every one beside the capture, with the usual suggested name. A file that exists
  is never replaced: the new one gets a number.
- **One squash with the chosen services** keeps one stream; a page number used by
  two services gets different subcodes.

## How the services are found

`SmartHeaderModel` cuts the stream where the header clock jumps. It is also cut
where the name changes and the clock does not (two channels on time, switched
live): the name is read from every 40 headers, and a new one counts after three
readings in a row, that is a piece of a few seconds. Between two different names
the cut is on the exact header.

The name is what stays the same in the headers of ordinary pages, without page
number, date and clock. Two pieces are one service when 70% of the letters agree
and no digit differs (RAI 1, RAI 2), and the day is not clearly another: a channel
recorded on two days is two entries, since its pages have changed. The longest
pieces give the names, so short or damaged ones join them. Clock jumps up to five
seconds are lost signal and do not make a new piece.

## How they are squashed

Each service is recovered from its own packets only, and the page in progress at
a cut ends there. The errors of the tape are learnt once, from all the chosen
services: they belong to the tape, and a short piece has too few receptions. The
other packets count as empty, so clock and soft candidates stay aligned.

## Results

| recording | services found | subpages, together | separate |
| --- | --- | --- | --- |
| c5_2 | CANALE5, TELEVIDEO | 249 | 66 + 185 |
| tmc2 | VIDEOFAX-2000, ITALIA 1 (no clock jump) | 1,047 | 218 + 852 |
| c5, tmc, tmc_2, i1, i1_2, r1, r4, r4_2 | one | | |

On c5, tmc_2 and r4_2 squashing the only service on its own gave the same bytes as
the ordinary squash.

## Limits

- A piece shorter than about three to eight seconds is not noticed when the clock
  does not jump.
- The day is the one most headers show: a recording across midnight is one service.
- Training the patterns still uses the whole recording, as they describe the tape.
