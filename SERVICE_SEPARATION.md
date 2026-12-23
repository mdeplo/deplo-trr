# Separating the broadcasters of a tape: design (deplo-trr fork)

Status: design, not implemented.

A tape often holds pieces of several channels. The squash already keeps the pages
of up to four services ([SMART_RECOVERY.md](SMART_RECOVERY.md)), but in one
stream: pages with the same number end up together, as if they were subpages of
one rotation. On c5_2 (4 minutes of CANALE5, then 10 seconds of TELEVIDEO) the two
services share pages 100, 101, 102, 103 and 777.

## What the user sees

When **Create squashed stream** is chosen and the recording holds more than one
service, the dialog starts with the list of what was found:

```
Services in the recording
[x] CANALE5     Sab 12 Ago   21:56:17 - 22:00:25   23 pages
[ ] TELEVIDEO   Sa 12 Ago    22:29:40 - 22:29:50   195 pages
( ) One squash with the chosen services
(o) One squash for each service
```

Each row opens to show its pieces (a service interrupted and resumed has more than
one), which can be excluded one by one, e.g. a few seconds of another recording at
the start. All services are ticked at first. With a single service nothing is
shown and nothing changes.

"One squash for each service" opens the first in the squash pane and saves every
one beside the capture, named after its date, time and service, as the squash
names already suggested by the app.

## How the pieces are found

1. `SmartHeaderModel` already cuts the stream where the header clock jumps, with
   the exact packet, the times and the rebuilt header of each piece. On c5_2 it
   finds the change at packet 198,462; on i1_2 the two pauses of one service.
2. To add: a cut where the name changes but the clock does not. Two channels both
   on time, switched live, give no jump. The letters of the headers, voted in
   windows of a few seconds, are compared with those before.
3. Pieces with the same name are one service. The name is what stays fixed in the
   header outside page number, date and clock; the comparison is the one of
   `SameService` (70% of the letters), which stands misread letters. The day is
   compared apart: the same service on two dates is two entries, since its pages
   have changed.
4. Pieces with too few headers or without a name (noise, a channel without
   Teletext) are listed as "unrecognised", unticked.

## How they are squashed

- Each service is squashed from its own packets only, so pages 100 of two
  channels never meet: no change to grouping, voting, changing parts or headers.
- The page being received at a cut is closed there, so rows of the next channel do
  not fall into it.
- The errors learnt from the tape are learnt once, on the whole recording: they
  belong to the tape and not to the channel, and a short piece has too few
  receptions to learn from.
- Soft candidates are read by packet number, so every piece keeps its offset.
- "One squash with the chosen services" gives the pages of each service their own
  subcodes; it is for browsing, not for publishing.

## Steps

1. `ServiceSegments` in the Core: pieces, names and services, with tests on built
   streams (clock jump, same clock with a new name, service resumed, noise).
2. `RecoverySquasher` over chosen packet ranges, with a shared error model.
3. The list in the dialog, saving one file for each service, Italian texts.
4. Comparison on c5_2 and csc5 (CANALE5 and TELEVIDEO): pages 100-103 and 777
   must come out once for each service, all other pages unchanged.
