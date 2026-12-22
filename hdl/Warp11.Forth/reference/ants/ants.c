/* The ants model of Ants.fs in plain C, one thread: what a processor of
 * this machine does with it, to set the bar for a design in lanes. It
 * starts from a world world.fsx wrote and, when that file says what the
 * world is after some ticks, holds itself to it.
 *   ants <world file> [ticks] [--all-out]
 * Built with -fopenmp, the scent's spreading is shared among the
 * processor's threads (OMP_NUM_THREADS); the ants take their turns on one,
 * in order, as the model has them. */
/*
 * --all-out starts with every ant out of the nest (the model lets one out a
 * tick), for timing a world whose ants would take long to all come out. */
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>

enum { fraction_bits = 16, one = 1 << fraction_bits };
static const int dropped = 60 * one, faintest = one / 20, strongest = 2 * one;

typedef struct {
    int x, y, heading, carrying;
    uint32_t generator;
} ant_t;

static int side, ant_count, diffusion, evaporation, ticks, stored;
static int sines[360];
static int *scent, *spare, *food, *given;
static ant_t *ants;

static inline int times(int a, int b) { return (int)(((int64_t)a * b) >> fraction_bits); }
static inline int turned(int heading, int by) { return (heading + by + 360) % 360; }
static inline int across(int heading) { return sines[heading]; }
static inline int up(int heading) { return sines[turned(heading, 90)]; }

static inline uint32_t scramble(uint32_t word) {
    uint32_t a = word ^ (word >> 16), b = a * 0x7FEB352Du, c = b ^ (b >> 15), d = c * 0x846CA68Bu;
    return d ^ (d >> 16);
}

static inline int draw(uint32_t *generator, int below) {
    *generator += 0x9E3779B9u;
    return (int)(((uint64_t)scramble(*generator) * (uint32_t)below) >> 32);
}

static inline int from_nest(int column, int row) {
    int a = column - side / 2, b = row - side / 2;
    return a * a + b * b;
}

/* The patch a step ahead at by degrees from where the ant faces, or -1 past
 * the world's edge. */
static inline int ahead(const ant_t *ant, int heading, int by) {
    int turn = turned(heading, by);
    int column = (ant->x + across(turn)) >> fraction_bits, row = (ant->y + up(turn)) >> fraction_bits;
    return column >= 0 && column < side && row >= 0 && row < side ? row * side + column : -1;
}

static inline int nest_distance_ahead(const ant_t *ant, int by) {
    int at = ahead(ant, ant->heading, by);
    return at < 0 ? 0x7FFFFFFF : from_nest(at % side, at / side);
}

static inline int scent_ahead(const ant_t *ant, int by) {
    int at = ahead(ant, ant->heading, by);
    return at < 0 ? 0 : scent[at];
}

static void turn(ant_t *ant) {
    int column = ant->x >> fraction_bits, row = ant->y >> fraction_bits, here = row * side + column;
    int heading = ant->heading, carrying = ant->carrying, drops = 0;
    int takes = !ant->carrying && food[here] > 0;

    if (ant->carrying) {
        if (from_nest(column, row) < 25) {
            heading = turned(heading, 180);
            carrying = 0;
        } else {
            int straight = nest_distance_ahead(ant, 0), right = nest_distance_ahead(ant, 45), left = nest_distance_ahead(ant, -45);
            if (right < straight || left < straight) heading = turned(heading, right < left ? 45 : -45);
            drops = 1;
        }
    } else if (takes) {
        heading = turned(heading, 180);
        carrying = 1;
    } else if (scent[here] >= faintest && scent[here] < strongest) {
        int straight = scent_ahead(ant, 0), right = scent_ahead(ant, 45), left = scent_ahead(ant, -45);
        if (right > straight || left > straight) heading = turned(heading, right > left ? 45 : -45);
    }

    int right = draw(&ant->generator, 40), left = draw(&ant->generator, 40);
    heading = turned(turned(heading, right), -left);
    if (ahead(ant, heading, 0) < 0) heading = turned(heading, 180);
    if (ahead(ant, heading, 0) >= 0) {
        ant->x += across(heading);
        ant->y += up(heading);
    }

    if (takes) food[here]--;
    if (drops) scent[here] += dropped;
    if (ant->carrying && !carrying) stored++;
    ant->heading = heading;
    ant->carrying = carrying;
}

/* Each patch's share is worked out once and added by each neighbour,
 * which gives the same sums as the model's working it out for each. */
static void spread(void) {
    int share = one * diffusion / 800, kept = one * (100 - evaporation) / 100;
#pragma omp parallel for
    for (int at = 0; at < side * side; at++) given[at] = times(scent[at], share);

#pragma omp parallel for
    for (int row = 1; row < side - 1; row++) {
        const int *above = given + (row - 1) * side, *middle = given + row * side, *below = given + (row + 1) * side;
        for (int column = 1; column < side - 1; column++) {
            int arriving = above[column - 1] + above[column] + above[column + 1] + middle[column - 1] + middle[column + 1] + below[column - 1] +
                           below[column] + below[column + 1];
            int at = row * side + column;
            spare[at] = times(scent[at] - 8 * middle[column] + arriving, kept);
        }
    }

    for (int row = 0; row < side; row++)
        for (int column = 0; column < side; column++) {
            if (row > 0 && row < side - 1 && column > 0 && column < side - 1) continue;
            int arriving = 0, neighbours = 0;
            for (int down = row > 0 ? row - 1 : 0; down <= (row < side - 1 ? row + 1 : side - 1); down++)
                for (int along = column > 0 ? column - 1 : 0; along <= (column < side - 1 ? column + 1 : side - 1); along++)
                    if (down != row || along != column) {
                        arriving += given[down * side + along];
                        neighbours++;
                    }
            int at = row * side + column;
            spare[at] = times(scent[at] - neighbours * given[at] + arriving, kept);
        }

    int *swap = scent;
    scent = spare;
    spare = swap;
}

static void tick(void) {
    int out = ticks < ant_count ? ticks : ant_count;
    for (int number = 0; number < out; number++) turn(&ants[number]);
    spread();
    ticks++;
}

static double seconds(void) {
    struct timespec now;
    clock_gettime(CLOCK_MONOTONIC, &now);
    return now.tv_sec + now.tv_nsec * 1e-9;
}

int main(int argc, char **argv) {
    if (argc < 2) {
        fprintf(stderr, "usage: ants <world file> [ticks] [--all-out]\n");
        return 2;
    }

    FILE *world = fopen(argv[1], "r");
    if (!world || fscanf(world, "%d %d %d %d", &side, &ant_count, &diffusion, &evaporation) != 4) return 2;
    for (int degree = 0; degree < 360; degree++) fscanf(world, "%d", &sines[degree]);
    int patches = side * side;
    scent = calloc(patches, sizeof(int));
    spare = calloc(patches, sizeof(int));
    food = calloc(patches, sizeof(int));
    given = calloc(patches, sizeof(int));
    ants = calloc(ant_count, sizeof(ant_t));
    for (int at = 0; at < patches; at++) fscanf(world, "%d", &food[at]);
    for (int number = 0; number < ant_count; number++) {
        ant_t *ant = &ants[number];
        fscanf(world, "%d %d %d %d %u", &ant->x, &ant->y, &ant->heading, &ant->carrying, &ant->generator);
    }

    int wanted_ticks = -1;
    long long wanted_stored = 0, wanted_food = 0, wanted_scent = 0;
    unsigned long long wanted_ants = 0;
    if (fscanf(world, " after %d %lld %lld %lld %llu", &wanted_ticks, &wanted_stored, &wanted_food, &wanted_scent, &wanted_ants) != 5) wanted_ticks = -1;
    fclose(world);

    int run = argc > 2 && argv[2][0] != '-' ? atoi(argv[2]) : (wanted_ticks > 0 ? wanted_ticks : 1000);
    int all_out = argc > 2 && !strcmp(argv[argc - 1], "--all-out");
    if (all_out) ticks = ant_count;

    double began = seconds();
    for (int step = 0; step < run; step++) tick();
    double took = seconds() - began;

    long long food_left = 0, scent_all = 0;
    unsigned long long folded = 0;
    for (int at = 0; at < patches; at++) {
        food_left += food[at];
        scent_all += scent[at];
    }
    for (int number = 0; number < ant_count; number++) {
        const ant_t *ant = &ants[number];
        folded = folded * 1000003ULL + (uint64_t)(uint32_t)ant->x * 31ULL + (uint64_t)(uint32_t)ant->y * 17ULL + (uint64_t)ant->heading * 7ULL + (uint64_t)ant->carrying;
    }

    printf("side %d, %d ants%s, %d ticks: %.6f s, %.1f ticks a second, %.1f ns a tick; stored %d, food left %lld\n", side, ant_count,
           all_out ? " all out" : "", run, took, run / took, took / run * 1e9, stored, food_left);

    if (wanted_ticks == run && !all_out) {
        int right = stored == wanted_stored && food_left == wanted_food && scent_all == wanted_scent && folded == wanted_ants;
        printf("%s: stored %d/%lld, food %lld/%lld, scent %lld/%lld, ants %llu/%llu\n", right ? "as the model has it" : "WRONG", stored, wanted_stored,
               food_left, wanted_food, scent_all, wanted_scent, folded, wanted_ants);
        return right ? 0 : 1;
    }
    return 0;
}
