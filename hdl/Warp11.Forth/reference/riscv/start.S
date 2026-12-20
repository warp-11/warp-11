    .section .text.start
    .globl _start
_start:
    la   sp, stack_top
    call kernel
    li   t0, 0x80000000
    sw   a0, 0(t0)
1:  j    1b
