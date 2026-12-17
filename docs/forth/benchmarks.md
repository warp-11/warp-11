# Benchmarks against NetLogo

The time each problem takes on NetLogo and on the KV260, a row a problem. One problem so far. How the model is laid out on the cores, how each figure was measured and where a round's cycles go are on [Agent models: how fast](agent-models.md).

## The figures

| Problem | NetLogo, seconds | KV260, seconds | Warp factor | Build configuration |
| --- | ---: | ---: | ---: | --- |
| Minority Game, 501 traders, 10,000 rounds | 8.962 | 0.3605 | 24.9 | Sixteen Forth cores at 100 MHz, four thread slots a core, 31 or 32 traders a core. A trader is a Forth thread; the arithmetic of its turn is done by a hardware unit beside its core that it sends a message to; the foremen are a tree; a trader's and a foreman's own cells are blocks of a memory on their core. 98,168 LUTs (83.8% of the part), 104 block RAM tiles, 544 DSPs, 0.105 ns to spare at 100 MHz. Build `forth-minority-cores-16-501-unit-records`, 2026-12-16. NetLogo 7.0.3 with no window, one thread of an i7-11800H, Java 25. |

## What the columns are

- **NetLogo, seconds.** The Minority Game from NetLogo's models library at its defaults, run through BehaviorSpace: setup, 2,000 ticks to warm the Java runtime up, then 10,000 ticks whose seconds NetLogo's own timer reports. Three runs (8.820, 8.983 and 8.962 s), the middle one taken.
- **KV260, seconds.** The board ran 27,737 rounds a second, counted over three seconds of `go` forever by the host's clock, one run. That is 3,605 cycles a round at 100 MHz, and 10,000 rounds at that rate are 0.3605 s. The board was not stopped at 10,000 rounds; the figure is worked out from the rate.
- **Warp factor.** NetLogo's seconds divided by the KV260's.

## What is and is not the same

The rule of the game is the same, and the board's run was held to the same game written in F# at tick 88,045, and again with 51 traders at tick 281,332. The random numbers are not the same, so the two play rounds of the same work and not the same rounds. NetLogo's model is run as it ships and does more each tick: it also moves and recolours every turtle, works out the mean and the standard deviation of the scores and adds a point to a plot. The board's figure counts everything from one round to the next, messages and all. More on each is on [the agent model page](agent-models.md#what-is-and-is-not-the-same-in-the-three).
