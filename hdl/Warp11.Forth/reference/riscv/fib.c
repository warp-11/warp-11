unsigned asked = 34;

static unsigned fib(unsigned n) { return n < 2 ? n : fib(n - 1) + fib(n - 2); }

unsigned kernel(void) { return fib(asked); }
