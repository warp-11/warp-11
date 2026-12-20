#include <stdint.h>

#define FRACTION_BITS 28
#define COLUMNS 32
#define ROWS 24
#define LIMIT 32
#define STEP (384 << 16)
#define LEFT (-(8192 << 16))
#define TOP (-(4608 << 16))

static int32_t multiply(int32_t a, int32_t b) {
    int64_t whole = ((int64_t)a * b) >> FRACTION_BITS;
    if (whole > INT32_MAX) return INT32_MAX;
    if (whole < INT32_MIN) return INT32_MIN;
    return (int32_t)whole;
}

static unsigned escape(int32_t cx, int32_t cy) {
    const uint32_t four = (uint32_t)4 << FRACTION_BITS;
    unsigned n = 0;
    int32_t x = 0;
    int32_t y = 0;

    for (;;) {
        int32_t next_y = (int32_t)(2 * (uint32_t)multiply(x, y) + (uint32_t)cy);
        int32_t y2 = multiply(y, y);
        int32_t x2 = multiply(x, x);

        if ((uint32_t)x2 + (uint32_t)y2 >= four) return n;
        n++;
        if (n == LIMIT) return n;
        x = (int32_t)((uint32_t)x2 - (uint32_t)y2 + (uint32_t)cx);
        y = next_y;
    }
}

unsigned kernel(void) {
    unsigned sum = 0;

    for (int row = 0; row < ROWS; row++) {
        int32_t cy = TOP + row * STEP;
        for (int column = 0; column < COLUMNS; column++) sum += escape(LEFT + column * STEP, cy);
    }

    return sum;
}
