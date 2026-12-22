// Hazard3 on a core_memory, the memory a block RAM gives it. A write at
// 0x80000000 is the program's answer; one at 0x80000004 is a mark, said
// with the cycle it came at on the error stream and nothing more. Nothing counts this core's
// instructions: the same program on PicoRV32 runs the same ones.
module bench_hazard3 #(
    parameter MULTIPLY = 0,
    parameter WORDS = 65536
) (
    input  wire        clk,
    input  wire        reset,
    output reg         finished,
    output reg  [31:0] answer,
    output wire        retired
);
    localparam INDEX_BITS = $clog2(WORDS);

    wire [31:0] i_haddr;
    wire [1:0]  i_htrans;
    wire [31:0] i_hrdata;
    wire [31:0] d_haddr;
    wire [1:0]  d_htrans;
    wire        d_hwrite;
    wire [2:0]  d_hsize;
    wire [31:0] d_hwdata;
    wire [31:0] d_hrdata;
    wire        pwrup_req;

    wire at_answer = d_haddr[31];
    wire [3:0] lanes = d_hsize == 3'd0 ? 4'b0001 << d_haddr[1:0]
                     : d_hsize == 3'd1 ? 4'b0011 << d_haddr[1:0]
                     : 4'b1111;
    reg answering;
    reg marking;
    reg [63:0] cycle;

    always @(posedge clk) begin
        answering <= d_htrans[1] && d_hwrite && at_answer && !d_haddr[2] && !reset;
        marking <= d_htrans[1] && d_hwrite && at_answer && d_haddr[2] && !reset;
        cycle <= reset ? 64'd0 : cycle + 64'd1;
        if (reset) begin
            finished <= 1'b0;
        end else if (answering) begin
            finished <= 1'b1;
            answer <= d_hwdata;
        end
        if (marking) $fdisplay(32'h80000002, "mark %0d %0d", cycle, d_hwdata);
    end

    assign retired = 1'b0;

    core_memory #(.WORDS(WORDS)) memory (
        .clk       (clk),
        .reset     (reset),
        .i_take    (i_htrans[1]),
        .i_index   (i_haddr[INDEX_BITS+1:2]),
        .i_word    (i_hrdata),
        .d_take    (d_htrans[1] && !at_answer),
        .d_write   (d_hwrite),
        .d_index   (d_haddr[INDEX_BITS+1:2]),
        .d_lanes   (lanes),
        .d_written (d_hwdata),
        .d_word    (d_hrdata)
    );

    hazard3_cpu_2port #(
        .RESET_VECTOR     (32'h0),
        .EXTENSION_A      (0),
        .EXTENSION_C      (0),
        .EXTENSION_M      (MULTIPLY),
        .MUL_FAST         (MULTIPLY),
        .MULH_FAST        (MULTIPLY),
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
        .d_hrdata              (d_hrdata),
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
endmodule
