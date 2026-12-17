\ Counters: two actors that each keep a count of their own.
\
\ setup makes the two counters. go sends each a poke of `amount` and
\ shows what their two counts add up to. Type either at the observer,
\ or press its button.

4 8 allocator room            \ blocks of 4 cells, 8 of them on the core

own boss                      \ who made this counter
own count                     \ what it has counted so far

1 10 1 1 slider amount        \ how much a poke adds
variable first                \ the first counter's name
variable second               \ the second counter's name
variable total                \ what the two counts add up to
variable ticks                \ pokes sent to each counter

monitor total
plot total
button setup
forever button go

: add ( amount -- )  count own@ +  count own! ;

\ A counter is a thread. It takes a block for its own cells, tells
\ whoever made it its name, and then answers every poke with its count.
: counter ( boss -- )
  room own-block  boss own!  0 count own!
  with self boss own@ send
  begin
    receive ( amount ) add
    with count own@ boss own@ send
  again ;

: hire ( -- name )  with self this-core spawn counter  receive ( name ) ;

: setup ( -- )  hire first !  hire second !  0 total !  0 ticks ! ;

: go ( -- )
  with amount @ first @ send
  with amount @ second @ send
  receive ( count ) receive ( count ) + total !
  ticks @ 1+ ticks ! ;

: main ( -- ) ;
