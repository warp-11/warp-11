// hazard3_cores and RiscvNetwork (network.fsx, emitted for as many cores)
// joined, for the simulator: run from the directory the cores' images are
// in, with +rounds=n for what the cores read as their setting.
module bench_cluster #(
    parameter CORES = 16
) (
    input  wire        clk,
    input  wire        reset,
    output wire        finished,
    output wire [31:0] answer,
    output wire        retired
);
    wire [2*CORES-1:0]  select;
    wire [CORES-1:0]    write;
    wire [CORES-1:0]    read;
    wire [32*CORES-1:0] written;
    wire [32*CORES-1:0] from_port;
    reg  [31:0]         rounds;

    initial if (!$value$plusargs("rounds=%d", rounds)) rounds = 32'd0;

    assign retired = 1'b0;

    RiscvNetwork network (
        .clk         (clk),
        .rst         (reset),
        .select      (select),
        .write       (write),
        .read        (read),
        .written     (written),
        .answer      (from_port),
        .undelivered ()
    );

    hazard3_cores #(.CORES(CORES)) cluster (
        .clk       (clk),
        .rst       (reset),
        .run       (1'b1),
        .setting   (rounds),
        .from_port (from_port),
        .select    (select),
        .write     (write),
        .read      (read),
        .written   (written),
        .answered  (finished),
        .answer    (answer)
    );
endmodule
