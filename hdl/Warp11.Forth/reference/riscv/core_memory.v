// A core's memory as block RAM gives it: two ports, each taking an address
// at a clock edge and having the word there after it. Instructions are
// read on one. Data is read and written on the other, and the bus brings a
// write's data a cycle after its address, when the port may already be
// wanted for the next read's address. A write whose data arrives while
// the port is not reading goes straight into the memory; one whose data
// arrives under a read is kept and goes in when the port is next not
// reading, which is before another can need keeping; and a read of the
// word that is kept, or is arriving, takes its lanes from there.
module core_memory #(
    parameter WORDS = 4096,
    parameter IMAGE = ""
) (
    input  wire                     clk,
    input  wire                     reset,
    input  wire                     i_take,
    input  wire [$clog2(WORDS)-1:0] i_index,
    output reg  [31:0]              i_word,
    input  wire                     d_take,
    input  wire                     d_write,
    input  wire [$clog2(WORDS)-1:0] d_index,
    input  wire [3:0]               d_lanes,
    input  wire [31:0]              d_written,
    output wire [31:0]              d_word
);
    localparam INDEX_BITS = $clog2(WORDS);

    (* ram_style = "block" *) reg [31:0] memory [0:WORDS-1];

    // What the memory starts as: the file IMAGE names, or in a simulator
    // with none named, the one +program= does.
    generate
        if (IMAGE != "") begin : from_image
            initial $readmemh(IMAGE, memory);
        end
`ifndef SYNTHESIS
        else begin : from_argument
            reg [1023:0] program_file;
            initial if ($value$plusargs("program=%s", program_file)) $readmemh(program_file, memory);
        end
`endif
    endgenerate

    always @(posedge clk) if (i_take) i_word <= memory[i_index];

    reg                  arriving;
    reg [INDEX_BITS-1:0] arriving_index;
    reg [3:0]            arriving_lanes;
    reg                  kept;
    reg [INDEX_BITS-1:0] kept_index;
    reg [3:0]            kept_lanes;
    reg [31:0]           kept_data;
    reg [31:0]           read_word;
    reg [3:0]            over_lanes;
    reg [31:0]           over_data;

    wire reading = d_take && !d_write;
    wire storing = (arriving || kept) && !reading;
    wire [INDEX_BITS-1:0] store_index = arriving ? arriving_index : kept_index;
    wire [3:0]            store_lanes = arriving ? arriving_lanes : kept_lanes;
    wire [31:0]           store_data = arriving ? d_written : kept_data;
    wire [INDEX_BITS-1:0] port_index = reading ? d_index : store_index;
    integer lane;

    always @(posedge clk) begin
        if (reading) read_word <= memory[port_index];
        for (lane = 0; lane < 4; lane = lane + 1)
            if (storing && store_lanes[lane]) memory[port_index][8*lane +: 8] <= store_data[8*lane +: 8];
    end

    always @(posedge clk) begin
        arriving <= d_take && d_write && !reset;
        if (d_take && d_write) begin
            arriving_index <= d_index;
            arriving_lanes <= d_lanes;
        end

        if (reset) begin
            kept <= 1'b0;
        end else if (arriving && reading) begin
            kept <= 1'b1;
            kept_index <= arriving_index;
            kept_lanes <= arriving_lanes;
            kept_data <= d_written;
        end else if (storing) begin
            kept <= 1'b0;
        end

        if (reading) begin
            over_lanes <= arriving && arriving_index == d_index ? arriving_lanes
                        : kept && kept_index == d_index ? kept_lanes
                        : 4'b0000;
            over_data <= arriving ? d_written : kept_data;
        end
    end

    genvar byte_lane;
    generate
        for (byte_lane = 0; byte_lane < 4; byte_lane = byte_lane + 1) begin : lanes
            assign d_word[8*byte_lane +: 8] = over_lanes[byte_lane] ? over_data[8*byte_lane +: 8] : read_word[8*byte_lane +: 8];
        end
    endgenerate
endmodule
