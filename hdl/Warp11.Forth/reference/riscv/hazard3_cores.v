// Several Hazard3 cores with their multipliers, each on a core_memory of
// its own, for a network of ports beside them (network.fsx): the cores'
// sides of the ports go out side by side, core 0 in the low bits. A core
// has its memory from 0, `setting` to read at 0x20000000, its port at
// 0x40000000, and a write at 0x80000000 is its answer. A write at
// 0x80000004 is a mark: nothing in hardware, and in a simulator core 0's
// is said with its cycle on the error stream. Core n's memory starts as
// the file image-nn.mem has it. The cores are held in reset while `run`
// is low.
module hazard3_cores #(
    parameter CORES = 16,
    parameter WORDS = 4096
) (
    input  wire                clk,
    input  wire                rst,
    input  wire                run,
    input  wire [31:0]         setting,
    input  wire [32*CORES-1:0] from_port,
    output wire [2*CORES-1:0]  select,
    output wire [CORES-1:0]    write,
    output wire [CORES-1:0]    read,
    output wire [32*CORES-1:0] written,
    output wire                answered,
    output wire [31:0]         answer
);
    localparam INDEX_BITS = $clog2(WORDS);

    wire               reset = rst || !run;
    wire [CORES-1:0]   done;
    wire [32*CORES-1:0] results;

    assign answered = |done;
    assign answer = results[31:0];

`ifndef SYNTHESIS
    reg [63:0] cycle;
    always @(posedge clk) cycle <= reset ? 64'd0 : cycle + 64'd1;
`endif

    genvar core;
    generate
        for (core = 0; core < CORES; core = core + 1) begin : cores
            localparam [7:0] TENS = 48 + core / 10;
            localparam [7:0] UNITS = 48 + core % 10;

            wire [31:0] i_haddr;
            wire [1:0]  i_htrans;
            wire [31:0] i_hrdata;
            wire [31:0] d_haddr;
            wire [1:0]  d_htrans;
            wire        d_hwrite;
            wire [2:0]  d_hsize;
            wire [31:0] d_hwdata;
            wire [31:0] from_memory;
            wire        pwrup_req;

            wire at_memory = d_haddr[31:29] == 3'b000;
            wire [3:0] lanes = d_hsize == 3'd0 ? 4'b0001 << d_haddr[1:0]
                             : d_hsize == 3'd1 ? 4'b0011 << d_haddr[1:0]
                             : 4'b1111;

            reg [2:0]  region;
            reg [1:0]  word;
            reg        writing;
            reg        reading;
            reg        finished;
            reg [31:0] result;

            wire at_setting = region == 3'b001;
            wire at_port = region == 3'b010;
            wire at_answer = region[2];

            always @(posedge clk) begin
                writing <= d_htrans[1] && d_hwrite && !reset;
                reading <= d_htrans[1] && !d_hwrite && !reset;
                if (d_htrans[1]) begin
                    region <= d_haddr[31:29];
                    word <= d_haddr[3:2];
                end
                if (reset) begin
                    finished <= 1'b0;
                end else if (writing && at_answer && !word[0]) begin
                    finished <= 1'b1;
                    result <= d_hwdata;
                end
`ifndef SYNTHESIS
                if (core == 0 && writing && at_answer && word[0]) $fdisplay(32'h80000002, "mark %0d %0d", cycle, d_hwdata);
`endif
            end

            assign select[2*core +: 2] = word;
            assign write[core] = writing && at_port;
            assign read[core] = reading && at_port;
            assign written[32*core +: 32] = d_hwdata;
            assign done[core] = finished;
            assign results[32*core +: 32] = result;

            core_memory #(
                .WORDS (WORDS),
                .IMAGE ({"image-", TENS, UNITS, ".mem"})
            ) memory (
                .clk       (clk),
                .reset     (reset),
                .i_take    (i_htrans[1]),
                .i_index   (i_haddr[INDEX_BITS+1:2]),
                .i_word    (i_hrdata),
                .d_take    (d_htrans[1] && at_memory),
                .d_write   (d_hwrite),
                .d_index   (d_haddr[INDEX_BITS+1:2]),
                .d_lanes   (lanes),
                .d_written (d_hwdata),
                .d_word    (from_memory)
            );

            hazard3_cpu_2port #(
                .RESET_VECTOR     (32'h0),
                .EXTENSION_A      (0),
                .EXTENSION_C      (0),
                .EXTENSION_M      (1),
                .MUL_FAST         (1),
                .MULH_FAST        (1),
                .CSR_M_MANDATORY  (0),
                .CSR_M_TRAP       (0),
                .BRANCH_PREDICTOR (1)
            ) cpu (
                .clk                   (clk),
                .clk_always_on         (clk),
                .rst_n                 (!reset),
                .pwrup_req             (pwrup_req),
                .pwrup_ack             (pwrup_req),
                .clk_en                (),
                .unblock_out           (),
                .unblock_in            (1'b0),
                .i_haddr               (i_haddr),
                .i_hwrite              (),
                .i_htrans              (i_htrans),
                .i_hsize               (),
                .i_hburst              (),
                .i_hprot               (),
                .i_hmastlock           (),
                .i_hmaster             (),
                .i_hready              (1'b1),
                .i_hresp               (1'b0),
                .i_hwdata              (),
                .i_hrdata              (i_hrdata),
                .d_haddr               (d_haddr),
                .d_hwrite              (d_hwrite),
                .d_htrans              (d_htrans),
                .d_hsize               (d_hsize),
                .d_hburst              (),
                .d_hprot               (),
                .d_hmastlock           (),
                .d_hmaster             (),
                .d_hexcl               (),
                .d_hready              (1'b1),
                .d_hresp               (1'b0),
                .d_hexokay             (1'b1),
                .d_hwdata              (d_hwdata),
                .d_hrdata              (at_port ? from_port[32*core +: 32] : at_setting ? setting : from_memory),
                .fence_i_vld           (),
                .fence_d_vld           (),
                .fence_rdy             (1'b1),
                .dbg_req_halt          (1'b0),
                .dbg_req_halt_on_reset (1'b0),
                .dbg_req_resume        (1'b0),
                .dbg_halted            (),
                .dbg_running           (),
                .dbg_data0_rdata       (32'h0),
                .dbg_data0_wdata       (),
                .dbg_data0_wen         (),
                .dbg_instr_data        (32'h0),
                .dbg_instr_data_vld    (1'b0),
                .dbg_instr_data_rdy    (),
                .dbg_instr_caught_exception (),
                .dbg_instr_caught_ebreak    (),
                .dbg_sbus_addr         (32'h0),
                .dbg_sbus_write        (1'b0),
                .dbg_sbus_size         (2'h0),
                .dbg_sbus_vld          (1'b0),
                .dbg_sbus_rdy          (),
                .dbg_sbus_err          (),
                .dbg_sbus_wdata        (32'h0),
                .dbg_sbus_rdata        (),
                .mhartid_val           (32'h0),
                .eco_version           (4'h0),
                .irq                   (1'b0),
                .soft_irq              (1'b0),
                .timer_irq             (1'b0)
            );
        end
    endgenerate
endmodule
