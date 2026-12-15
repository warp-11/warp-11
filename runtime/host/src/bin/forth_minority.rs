//! The Minority Game on a board, its traders and its observer threads of
//! one Forth core: start the game, wait for it, and write what the observer
//! said to two files.
//!
//!   forth_minority --layout forth_minority_axi_layout.rs --rounds rounds.bin --scores scores.bin \
//!       [--uio forth_minority_axi] [--buffer udmabuf-forth-minority-axi] [--seconds 60]
//!
//! Each file is its region's records in order, four cells of four bytes a
//! record, low byte first; `Warp11.Forth -- minority-check` holds them
//! against the game in F#. The game runs once a load of the bitstream: its
//! threads do not end. The arena is disarmed on every way out.

use std::fs::OpenOptions;
use std::io::Write;
use std::os::unix::fs::OpenOptionsExt;
use std::path::{Path, PathBuf};
use std::process::exit;
use std::time::{Duration, Instant};

use warp11_host::arena::BoardArena;
use warp11_host::mmap::{MmapWindow, O_SYNC};
use warp11_host::seam::{read_aperture_words, read_layout, read_region, resolve};
use warp11_host::udmabuf::{find_uio, Udmabuf};
use warp11_runtime::region::{Arena, RegionDevice};

const UNSAID: [u8; 4] = [0xA5, 0x5A, 0xA5, 0x5A];

fn usage() -> ! {
    eprintln!("usage: forth_minority --layout <seam.rs> --rounds <file> --scores <file> [--uio forth_minority_axi] [--buffer udmabuf-forth-minority-axi] [--seconds 60]");
    exit(2)
}

fn fail(what: impl std::fmt::Display) -> ! {
    eprintln!("{what}");
    exit(1)
}

/// A region as the seam lays it: where it starts in the arena, how many
/// records, and a record's bytes and stride.
struct Laid {
    offset: usize,
    records: usize,
    record_bytes: usize,
    stride: usize,
}

fn laid(seam: &Path, name: &str) -> Laid {
    let region = read_region(seam, name).unwrap_or_else(|e| fail(format!("no region '{name}': {e:?}")));
    Laid { offset: region.offset, records: region.records, record_bytes: region.record_bytes, stride: region.stride_bytes }
}

fn mark(arena: &mut BoardArena, region: &Laid, name: &str) {
    let mut whole = vec![0u8; region.records * region.stride];
    for at in 0..region.records {
        for cell in whole[at * region.stride..at * region.stride + region.record_bytes].chunks_exact_mut(4) {
            cell.copy_from_slice(&UNSAID);
        }
    }
    arena.write(region.offset, &whole).unwrap_or_else(|e| fail(format!("mark {name}: {e:?}")));
}

fn save(arena: &mut BoardArena, region: &Laid, name: &str, out: &Path) {
    let mut whole = vec![0u8; region.records * region.stride];
    arena.read(region.offset, &mut whole).unwrap_or_else(|e| fail(format!("read {name}: {e:?}")));
    let mut bytes = Vec::with_capacity(region.records * region.record_bytes);
    for at in 0..region.records {
        bytes.extend_from_slice(&whole[at * region.stride..at * region.stride + region.record_bytes]);
    }
    let mut file = std::fs::File::create(out).unwrap_or_else(|e| fail(format!("cannot create {}: {e}", out.display())));
    file.write_all(&bytes).unwrap_or_else(|e| fail(format!("cannot write {}: {e}", out.display())));
    println!("wrote {} records of {name} to {}", region.records, out.display());
}

fn main() {
    let mut layout = None;
    let mut rounds_out = None;
    let mut scores_out = None;
    let mut uio = "forth_minority_axi".to_string();
    let mut buffer = "udmabuf-forth-minority-axi".to_string();
    let mut seconds = 60u64;
    let mut args = std::env::args().skip(1);
    while let Some(arg) = args.next() {
        match arg.as_str() {
            "--layout" => layout = Some(PathBuf::from(args.next().unwrap_or_else(|| usage()))),
            "--rounds" => rounds_out = Some(PathBuf::from(args.next().unwrap_or_else(|| usage()))),
            "--scores" => scores_out = Some(PathBuf::from(args.next().unwrap_or_else(|| usage()))),
            "--uio" => uio = args.next().unwrap_or_else(|| usage()),
            "--buffer" => buffer = args.next().unwrap_or_else(|| usage()),
            "--seconds" => seconds = args.next().and_then(|s| s.parse().ok()).unwrap_or_else(|| usage()),
            _ => usage(),
        }
    }
    let seam = layout.unwrap_or_else(|| usage());
    let rounds_out = rounds_out.unwrap_or_else(|| usage());
    let scores_out = scores_out.unwrap_or_else(|| usage());

    let (registers, hash) = read_layout(&seam).unwrap_or_else(|e| fail(format!("cannot read {}: {e:?}", seam.display())));
    let offset = |name: &str| resolve(name, &registers).unwrap_or_else(|e| fail(e));
    let rounds = laid(&seam, "rounds");
    let scores = laid(&seam, "scores");

    let buf = Udmabuf::find(&buffer)
        .ok()
        .flatten()
        .unwrap_or_else(|| fail(format!("no u-dma-buf '{buffer}' — is the app loaded?")));
    println!("arena: {buffer} at 0x{:x}, {} bytes", buf.phys_addr, buf.size);
    let mut arena = BoardArena::open(buf).unwrap_or_else(|e| fail(format!("cannot map the arena: {e:?}")));

    let reg_path = find_uio(&uio).ok().flatten().unwrap_or_else(|| fail(format!("no uio node named '{uio}'")));
    let reg_file = OpenOptions::new()
        .read(true)
        .write(true)
        .custom_flags(O_SYNC)
        .open(&reg_path)
        .unwrap_or_else(|e| fail(format!("cannot open {}: {e}", reg_path.display())));
    let aperture = read_aperture_words(&seam).ok().flatten().map(|w| w * 4).unwrap_or(0x1000);
    let window = MmapWindow::open(&reg_file, 0, aperture).unwrap_or_else(|e| fail(format!("cannot map registers: {e:?}")));
    let mut device = RegionDevice::open(window, hash).unwrap_or_else(|e| fail(format!("the top did not answer as a region carrier: {e:?}")));

    mark(&mut arena, &rounds, "rounds");
    mark(&mut arena, &scores, "scores");

    device.arm(arena.base()).unwrap_or_else(|e| fail(format!("arm: {e:?}")));
    let get = |device: &mut RegionDevice<MmapWindow>, name: &str| device.get(offset(name)).unwrap_or_else(|e| fail(format!("{name}: {e:?}")));
    let began = Instant::now();
    device.set(offset("start"), 1).unwrap_or_else(|e| fail(format!("start: {e:?}")));

    while get(&mut device, "finished") == 0 && began.elapsed() < Duration::from_secs(seconds) {}

    let finished = get(&mut device, "finished") != 0;
    let cycles = get(&mut device, "cycles");
    let fault = get(&mut device, "fault");
    let undelivered = get(&mut device, "undelivered");
    println!("finished {finished}; cycles {cycles}; fault {fault}; undelivered {undelivered}; host waited {:?}", began.elapsed());

    if let Err(e) = device.disarm() {
        eprintln!("disarm failed: {e:?} — do not unload the app until it is disarmed");
        exit(1);
    }

    save(&mut arena, &rounds, "rounds", &rounds_out);
    save(&mut arena, &scores, "scores", &scores_out);

    if !finished {
        exit(1);
    }
}
