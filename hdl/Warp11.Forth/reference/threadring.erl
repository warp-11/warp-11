%% The thread ring, for setting against Warp 11 Forth's: processes in a ring
%% pass a count round, each one lower, until it runs out; the process
%% holding it then says so. One ring of 503 is the Benchmarks Game's
%% problem; several rings at once is the same thing many times over, which
%% is what many agents talking at once looks like.
%%
%%   erlc threadring.erl
%%   erl -noshell -run threadring main 1 503 50000000     one ring
%%   erl -noshell -run threadring main 16 16 3000000      sixteen rings
%%   erl -noshell +S 1 -run threadring main 1 503 50000000   one scheduler
-module(threadring).
-export([main/1, relay/2]).

relay(Next, Main) ->
    receive
        0 ->
            Main ! done;
        Count ->
            Next ! Count - 1,
            relay(Next, Main)
    end.

%% A ring is built backwards from its first process, so each new one is
%% told its successor; the first is then told the last.
build(First, 1, _Main) ->
    First;
build(Next, Left, Main) ->
    build(spawn(?MODULE, relay, [Next, Main]), Left - 1, Main).

first(Main) ->
    receive
        {last, Last} -> relay(Last, Main)
    end.

ring(Threads, Main) ->
    First = spawn(fun() -> first(Main) end),
    First ! {last, build(First, Threads, Main)},
    First.

finished(0) -> ok;
finished(Left) ->
    receive
        done -> finished(Left - 1)
    end.

main([RingsText, ThreadsText, HopsText]) ->
    Rings = list_to_integer(RingsText),
    Threads = list_to_integer(ThreadsText),
    Hops = list_to_integer(HopsText),
    Main = self(),
    Firsts = [ring(Threads, Main) || _ <- lists:seq(1, Rings)],
    Started = erlang:monotonic_time(microsecond),
    [First ! Hops || First <- Firsts],
    finished(Rings),
    Took = erlang:monotonic_time(microsecond) - Started,
    io:format("~p rings of ~p threads, ~p hops each: ~.3f s, ~.2f million hops a second, ~p schedulers~n",
              [Rings, Threads, Hops, Took / 1.0e6, Rings * Hops / Took, erlang:system_info(schedulers_online)]),
    halt().
