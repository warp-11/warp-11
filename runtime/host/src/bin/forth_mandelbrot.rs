//! The Forth Mandelbrot example on a board: start the program, wait for the
//! picture, and write the picture's cells to a file.
//!
//!   forth_mandelbrot --layout forth_mandelbrot_axi_layout.rs --out picture.bin \
//!       [--uio forth_mandelbrot_axi] [--buffer udmabuf-forth-mandelbrot-axi] [--seconds 60]
//!
//! Every cell of the region is set to a mark first, so a cell the program
//! never stored shows. The file is the cells in order, four bytes each, low
//! byte first; `Warp11.Forth -- mandel-check` holds it against software's.
//! The arena is disarmed on every way out.

use std::fs::OpenOptions;
use std::io::Write;
use std::os::unix::fs::OpenOptionsExt;
use std::path::PathBuf;
use std::process::exit;
use std::time::{Duration, Instant};

use warp11_host::arena::BoardArena;
use warp11_host::mmap::{MmapWindow, O_SYNC};
use warp11_host::seam::{read_aperture_words, read_layout, read_region, resolve};
use warp11_host::udmabuf::{find_uio, Udmabuf};
use warp11_runtime::region::{Arena, RegionDevice};

const UNSTORED: [u8; 4] = [0xA5, 0x5A, 0xA5, 0x5A];

fn usage() -> ! {
    eprintln!("usage: forth_mandelbrot --layout <seam.rs> --out <file> [--uio forth_mandelbrot_axi] [--buffer udmabuf-forth-mandelbrot-axi] [--seconds 60]");
    exit(2)
}

fn fail(what: impl std::fmt::Display) -> ! {
    eprintln!("{what}");
    exit(1)
}

fn main() {
    let mut layout = None;
    let mut out = None;
    let mut uio = "forth_mandelbrot_axi".to_string();
    let mut buffer = "udmabuf-forth-mandelbrot-axi".to_string();
    let mut seconds = 60u64;
    let mut args = std::env::args().skip(1);
    while let Some(arg) = args.next() {
        match arg.as_str() {
            "--layout" => layout = Some(PathBuf::from(args.next().unwrap_or_else(|| usage()))),
            "--out" => out = Some(PathBuf::from(args.next().unwrap_or_else(|| usage()))),
            "--uio" => uio = args.next().unwrap_or_else(|| usage()),
            "--buffer" => buffer = args.next().unwrap_or_else(|| usage()),
            "--seconds" => seconds = args.next().and_then(|s| s.parse().ok()).unwrap_or_else(|| usage()),
            _ => usage(),
        }
    }
    let seam = layout.unwrap_or_else(|| usage());
    let out = out.unwrap_or_else(|| usage());

    let (registers, hash) = read_layout(&seam).unwrap_or_else(|e| fail(format!("cannot read {}: {e:?}", seam.display())));
    let offset = |name: &str| resolve(name, &registers).unwrap_or_else(|e| fail(e));
    let picture = read_region(&seam, "picture").unwrap_or_else(|e| fail(format!("no region 'picture': {e:?}")));
    let records = picture.records;
    let record_bytes = picture.record_bytes;
    let cells = records * record_bytes / 4;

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

    let stride = picture.stride_bytes;
    let mut whole = vec![0u8; records * stride];
    for at in 0..records {
        for cell in whole[at * stride..at * stride + record_bytes].chunks_exact_mut(4) {
            cell.copy_from_slice(&UNSTORED);
        }
    }
    arena.write(picture.offset, &whole).unwrap_or_else(|e| fail(format!("mark the picture: {e:?}")));

    device.arm(arena.base()).unwrap_or_else(|e| fail(format!("arm: {e:?}")));
    let get = |device: &mut RegionDevice<MmapWindow>, name: &str| device.get(offset(name)).unwrap_or_else(|e| fail(format!("{name}: {e:?}")));
    let began = Instant::now();
    device.set(offset("start"), 1).unwrap_or_else(|e| fail(format!("start: {e:?}")));

    while get(&mut device, "finished") == 0 && began.elapsed() < Duration::from_secs(seconds) {}

    let finished = get(&mut device, "finished") != 0;
    let cycles = ((get(&mut device, "cycles_high") as u64) << 32) | get(&mut device, "cycles") as u64;
    let stored = get(&mut device, "stored");
    let fault = get(&mut device, "fault");
    let undelivered = get(&mut device, "undelivered");
    println!("finished {finished}; cycles {cycles}; stored {stored} of {cells}; fault {fault}; undelivered {undelivered}; host waited {:?}", began.elapsed());

    let mut counts = Vec::new();
    for what in ["lanes_working", "lanes_no_row", "lanes_blocked", "lanes_row_end", "farm_held", "farm_sent", "cores_refusing", "cores_taking", "stores_waiting", "writer_held", "writer_taking"] {
        if let (Ok(low), Ok(high)) = (resolve(what, &registers), resolve(&format!("{what}_high"), &registers)) {
            counts.push((what, ((device.get(high).unwrap_or(0) as u64) << 32) | device.get(low).unwrap_or(0) as u64));
        }
    }
    let lane_cycles: u64 = counts.iter().filter(|(what, _)| what.starts_with("lanes_")).map(|(_, count)| count).sum();
    for (what, count) in &counts {
        if what.starts_with("lanes_") {
            println!("{what}: {count} ({:.1}% of lane-cycles)", 100.0 * *count as f64 / lane_cycles as f64);
        } else {
            println!("{what}: {count} ({:.3} a cycle)", *count as f64 / cycles as f64);
        }
    }

    if let Err(e) = device.disarm() {
        eprintln!("disarm failed: {e:?} — do not unload the app until it is disarmed");
        exit(1);
    }

    arena.read(picture.offset, &mut whole).unwrap_or_else(|e| fail(format!("read the picture: {e:?}")));
    let mut bytes = Vec::with_capacity(cells * 4);
    for at in 0..records {
        bytes.extend_from_slice(&whole[at * stride..at * stride + record_bytes]);
    }
    let mut file = std::fs::File::create(&out).unwrap_or_else(|e| fail(format!("cannot create {}: {e}", out.display())));
    file.write_all(&bytes).unwrap_or_else(|e| fail(format!("cannot write {}: {e}", out.display())));
    println!("wrote {} cells to {}", cells, out.display());

    if !finished {
        exit(1);
    }
}
