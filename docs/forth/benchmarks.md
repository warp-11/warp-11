# Benchmarks against NetLogo

The time each problem takes on NetLogo and on the KV260, a row a problem. Two problems so far. How the model is laid out on the cores, how each figure was measured and where a round's cycles go are on [Agent models: how fast](agent-models.md).

## The figures

| Problem | NetLogo, seconds | KV260, seconds | Warp factor | Build configuration |
| --- | ---: | ---: | ---: | --- |
| Minority Game, 501 traders, 10,000 rounds | 8.962 | 0.3458 | 25.9 | Thirty-two Forth cores at 100 MHz on a ring, two thread slots a core. Each core has one actor that holds its 15 or 16 traders as records in a block of the core's UltraRAM and takes each one's turn in Forth; the actors are a tree. No hardware unit. 86,822 LUTs (74% of the part), 112 block RAM tiles, 32 UltraRAM blocks, 320 DSPs, 0.339 ns to spare at 100 MHz. Build `forth-minority-cores-32-501-group-ring-2slots`, 2026-12-19. NetLogo 7.0.3 with no window, one thread of an i7-11800H, Java 25. |
| Ants, 125 ants on 71 by 71 patches, the first 1,000 ticks | 0.621 | 0.662 | 0.94 | Sixteen Forth cores at 100 MHz on a ring, four thread slots a core. The world is cut into sixteen tiles; each core has one actor that holds its tile's patches and the ants on them in a block of the core's UltraRAM, and all of a tick is Forth. 58,790 LUTs (50%), 91.5 block RAM tiles, 16 UltraRAM blocks, 272 DSPs. Build `forth-ants-16-ring-lean`, 2026-12-19. NetLogo as above. |

The Minority Game with a hardware unit beside each of sixteen cores that works out a trader's turn runs 10,000 rounds in 0.3605 s, 24.9 times NetLogo (build `forth-minority-cores-16-501-unit-records`, 2026-12-16, 98,168 LUTs).

## What the columns are

- **NetLogo, seconds.** The Minority Game from NetLogo's models library at its defaults, run through BehaviorSpace: setup, 2,000 ticks to warm the Java runtime up, then 10,000 ticks whose seconds NetLogo's own timer reports. Three runs (8.820, 8.983 and 8.962 s), the middle one taken.
- **KV260, seconds.** The board ran the Minority Game at 28,918 rounds a second, counted over three seconds of `go` forever by the host's clock, one run. That is 3,458 cycles a round at 100 MHz, and 10,000 rounds at that rate are 0.3458 s. The board was not stopped at 10,000 rounds; the figure is worked out from the rate. Ants ran 810 ticks in 0.54 s and 774 in 0.51 s from its setup, 1,510 ticks a second, and 1,000 ticks at that rate are 0.662 s. NetLogo's Ants ran its first 1,000 ticks at 1,610 a second.
- **Warp factor.** NetLogo's seconds divided by the KV260's.

## What is and is not the same

The rule of the game is the same, and the board's run was held to the same game written in F# at tick 87,800, and again with 51 traders at tick 206,586. The random numbers are not the same, so the two play rounds of the same work and not the same rounds. NetLogo's model is run as it ships and does more each tick: it also moves and recolours every turtle, works out the mean and the standard deviation of the scores and adds a point to a plot. The board's figure counts everything from one round to the next, messages and all. More on each is on [the agent model page](agent-models.md#what-is-and-is-not-the-same-in-the-three).

Ants on the board is the model written from NetLogo's description, and its F# form was held to NetLogo's by when each pile of food runs out, over 300 runs of each. A run on the board is not held to the F# model tick by tick, as a run in the simulator is: it ended with all 125 ants on the tiles and, by tick 1,769, all 301 pieces of food home. Ants is faster on the board once the food is gone (2,100 ticks a second over 6,300 ticks), which NetLogo was not timed at.
