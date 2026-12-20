# switch_stacks(uint32_t **leaving, uint32_t *entering): the registers a
# call keeps go onto the stack being left, that stack's pointer goes where
# `leaving` says, and the same registers come off the stack entered.
    .text
    .globl switch_stacks
switch_stacks:
    addi sp, sp, -64
    sw   ra,   0(sp)
    sw   s0,   4(sp)
    sw   s1,   8(sp)
    sw   s2,  12(sp)
    sw   s3,  16(sp)
    sw   s4,  20(sp)
    sw   s5,  24(sp)
    sw   s6,  28(sp)
    sw   s7,  32(sp)
    sw   s8,  36(sp)
    sw   s9,  40(sp)
    sw   s10, 44(sp)
    sw   s11, 48(sp)
    sw   sp,   0(a0)
    mv   sp,  a1
    lw   ra,   0(sp)
    lw   s0,   4(sp)
    lw   s1,   8(sp)
    lw   s2,  12(sp)
    lw   s3,  16(sp)
    lw   s4,  20(sp)
    lw   s5,  24(sp)
    lw   s6,  28(sp)
    lw   s7,  32(sp)
    lw   s8,  36(sp)
    lw   s9,  40(sp)
    lw   s10, 44(sp)
    lw   s11, 48(sp)
    addi sp, sp, 64
    ret

# Where a new thread's first switch returns to: spawn left what it is to
# run in s0 and what it is given in s1 and s2.
    .globl thread_begin
thread_begin:
    mv   a0, s1
    mv   a1, s2
    jalr s0
    j    thread_end
