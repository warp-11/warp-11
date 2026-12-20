#define SIZE 8190
#define PASSES 10

static unsigned char flags[SIZE + 1];

static unsigned pass(void) {
    unsigned count = 0;

    for (unsigned i = 0; i < SIZE; i++) flags[i] = 1;

    for (unsigned i = 0; i < SIZE; i++) {
        if (flags[i]) {
            unsigned prime = i + i + 3;
            for (unsigned k = i + prime; k < SIZE; k += prime) flags[k] = 0;
            count++;
        }
    }

    return count;
}

unsigned kernel(void) {
    unsigned count = 0;
    for (unsigned left = PASSES; left != 0; left--) count = pass();
    return count;
}
