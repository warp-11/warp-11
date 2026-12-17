# Warp11.ForthView: a model's window, and the Forth workbench in it

A window at a Forth core, laid out as NetLogo's is: an **Interface** tab
with the model's buttons, sliders, monitors and plots, an **Info** tab
with its notes, a **Code** tab that is the Forth workbench, and under
all three a line typed at the observer. It is a component, as
`Warp11.SimView` is; `Warp11.ForthView.Desktop` is the head that runs it.

```sh
dotnet run --project Warp11.ForthView.Desktop                # opens with the Minority Game
dotnet run --project Warp11.ForthView.Desktop -- my.fth      # opens the first core with a file
dotnet run --project Warp11.ForthView.Desktop -- Warp11.ForthView/examples/counters.fth   # two actors with a slider, a monitor and a plot
dotnet run --project Warp11.ForthView.Desktop -- --checks    # the checks, no window
dotnet run --project Warp11.ForthView.Desktop -- --board 192.168.1.172   # the Minority Game on a KV260
```

A walk through the window from nothing, with the counters example, is
`docs/forth/getting-started.md`.

## On a board

`--board <address>` puts first among the cores the Minority Game's core
on a KV260: 101 traders on 4 slots, about 2,800 ticks a second where the
simulator plays two. What it needs, once:

```sh
dotnet run --project Warp11.Forth -- minority-model-board ../hardware/build/forth-minority-model
../hardware/build/forth-minority-model/build.sh        # the bitstream; install its app/ as build.sh says
(cd ../runtime && cargo build --release --target aarch64-unknown-linux-musl -p warp11-host --bin warp11_forward)
# on the board, in ~/warp11-driver: warp11_forward, and forth-minority-model/ holding the build's
# *_layout.rs and shell.json
```

Load and `setup` then load the app afresh over `ssh` (about five
seconds), start `warp11_forward` on the board, and reach the core
through it; the window reads the variables four times a second while
the board runs by itself. `warp11_forward` lets whoever reaches its port
read and write the design's registers, so it belongs on a bench network.

## A model's interface is words of its program

Written outside any definition, or typed at the observer while the
model runs, when the widget appears at once:

```forth
1 21 2 11 slider number     \ a variable, set by a slider: least, most, step, start
variable ones
monitor history             \ a variable, shown
plot ones                   \ a variable, drawn against the ticks
button setup                \ a word, run at the observer
forever button go           \ a word, run again and again until stopped
```

They are the workbench's and cost the core nothing. A NetLogo global is
a Forth `variable`; `ticks` is the variable a model counts its ticks
in. `setup` and `go` are words by custom, as in NetLogo, and are run by
the observer, which is the thread the line at the bottom is typed at.
Pressing `setup` begins from a fresh core, as NetLogo's begins with
`clear-all`, keeping what the sliders have been set to. `go` pressed
forever ends at the next tick once it is stopped. The Info tab shows
the comment the program opens with.

## The Code tab

- **Core** chooses what Load makes: the Minority Game's core (an
  observer and up to 21 traders as threads on 2 slots), or a plain core.
  Both are in the simulator.
- **Load** makes a fresh core running the program. A program that does
  not compile says why and leaves the core there was.
- **Start** starts a thread on the word named beside it. **Break** sets
  a break at that word's first instruction, or takes it away.
- **Threads** lists the threads in the core's slots, each with where it
  is, and in a core with more threads than slots which thread it is.
  Choosing one shows its two stacks and its own cells by name, with
  **Stop**, **Step** and **Resume**.
- **The line at the bottom** runs what is typed on the observer's
  thread, whose stack stays from line to line; a line that begins with
  `:` is a definition and is kept; one that begins with `/` is a
  debugger command (`/threads`, `/read 0`, `/break word 4`).

## How it is put together

The window is a thin client. It keeps no model and no list of widgets;
each quarter second it asks the session for the threads, the widgets
and the variables they show. The session is `Workbench`, in the
window's own program for now.

| file | what |
|---|---|
| `Workbench.fs` | the session, with no window: `Workbench` over `Repl.Console`, the cores it can make (`Core`), and a model's widgets, variables and buttons |
| `Checks.fs` | that held to what it says, by script |
| `View.fs` | the window |

A core is a `Core`: a name, a program to open with, and how a core
running a program is made and reached. The game's is
`Minority.workbenchDesign`, whose variables are in a memory the host
reaches as well as the core (`OnBoard.variablesBehind`); the plain one
is the REPL design (`OnBoard.replDesignOf`), sixteen slots, 16-bit
cells, no ports and no variables the host can reach.

Not here yet: a view of the world, since no
model has agents with a place; `memory` and `strategies` as sliders
(the market is the core's own); a thread that is put away, in the list
of threads; breaks set from a line of the program; a word changed while
the core runs; dragging a widget; a board other than the KV260, or a
model other than the game, on one. A core in the simulator is moved on
from the window's own thread, so the game plays about two ticks a
second there and the window is a little slow to answer while it does.
`notes/ABM_WINDOW.md` and `notes/FORTH_WORKBENCH.md` are the plans.
