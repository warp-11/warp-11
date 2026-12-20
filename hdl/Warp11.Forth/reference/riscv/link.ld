/* .bss is not cleared at start: the memory is a block RAM whose contents
   come with the design, zero where the program has nothing, as the Forth
   cores' memories do. */
MEMORY { ram (rwx) : ORIGIN = 0, LENGTH = 256K }
ENTRY(_start)
SECTIONS {
    .text   : { *(.text.start) *(.text*) } > ram
    .rodata : { *(.rodata*) *(.srodata*) } > ram
    .data   : { *(.data*) *(.sdata*) } > ram
    .bss    : { *(.bss*) *(.sbss*) *(COMMON) } > ram
    stack_top = DEFINED(ram_top) ? ram_top : ORIGIN(ram) + LENGTH(ram);
    /DISCARD/ : { *(.note*) *(.comment) *(.eh_frame*) *(.riscv.attributes) }
}
