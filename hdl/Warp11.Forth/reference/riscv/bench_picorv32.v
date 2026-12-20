// PicoRV32 on a memory that answers the cycle after it is asked, as a
// block RAM does and as PicoRV32's own Dhrystone bench has it. A write at
// or above 0x80000000 is the program's answer. `retired` is one cycle
// high for each instruction begun, the condition the core's own
// instruction counter counts by.
module bench_picorv32 #(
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

    reg [31:0] memory [0:WORDS-1];
    reg [1023:0] program_file;
    initial if ($value$plusargs("program=%s", program_file)) $readmemh(program_file, memory);

    wire        mem_valid;
    wire [31:0] mem_addr;
    wire [31:0] mem_wdata;
    wire [3:0]  mem_wstrb;
    reg         mem_ready;
    reg  [31:0] mem_rdata;
    integer lane;

    assign retired = cpu.launch_next_insn;

    always @(posedge clk) begin
        mem_ready <= 1'b0;
        if (reset) begin
            finished <= 1'b0;
        end else if (mem_valid && !mem_ready) begin
            mem_ready <= 1'b1;
            if (mem_addr[31]) begin
                if (|mem_wstrb) begin
                    finished <= 1'b1;
                    answer <= mem_wdata;
                end
            end else begin
                mem_rdata <= memory[mem_addr[INDEX_BITS+1:2]];
                for (lane = 0; lane < 4; lane = lane + 1)
                    if (mem_wstrb[lane]) memory[mem_addr[INDEX_BITS+1:2]][8*lane +: 8] <= mem_wdata[8*lane +: 8];
            end
        end
    end

    picorv32 #(
        .ENABLE_COUNTERS   (0),
        .ENABLE_COUNTERS64 (0),
        .CATCH_MISALIGN    (0),
        .CATCH_ILLINSN     (0),
        .ENABLE_FAST_MUL   (MULTIPLY),
        .ENABLE_DIV        (MULTIPLY),
        .BARREL_SHIFTER    (MULTIPLY)
    ) cpu (
        .clk         (clk),
        .resetn      (!reset),
        .trap        (),
        .mem_valid   (mem_valid),
        .mem_instr   (),
        .mem_ready   (mem_ready),
        .mem_addr    (mem_addr),
        .mem_wdata   (mem_wdata),
        .mem_wstrb   (mem_wstrb),
        .mem_rdata   (mem_rdata),
        .mem_la_read (),
        .mem_la_write(),
        .mem_la_addr (),
        .mem_la_wdata(),
        .mem_la_wstrb(),
        .pcpi_valid  (),
        .pcpi_insn   (),
        .pcpi_rs1    (),
        .pcpi_rs2    (),
        .pcpi_wr     (1'b0),
        .pcpi_rd     (32'h0),
        .pcpi_wait   (1'b0),
        .pcpi_ready  (1'b0),
        .irq         (32'h0),
        .eoi         (),
        .trace_valid (),
        .trace_data  ()
    );
endmodule
