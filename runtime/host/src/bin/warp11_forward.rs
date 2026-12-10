//! A design's registers, reached from another computer: this runs on the
//! board, opens the build's register window as any tool here does, and
//! answers the register protocol a UART board speaks on a TCP connection.
//! A host program that reaches a UART board through a serial port reaches
//! this board through a socket, with the same frames.
//!
//!   warp11_forward --board out/ [--listen 0.0.0.0:7411] [--port <tty>]
//!
//! `--port` is the serial line, for a build reached over one: the same
//! forwarding then puts a UART board on the network.
//!
//! One connection at a time. Whoever can reach the port can read and write
//! the design's registers, so it belongs on a bench network.

use std::io::{Read, Write};
use std::net::{TcpListener, TcpStream};
use std::path::{Path, PathBuf};
use warp11_host::connection::Connection;
use warp11_host::serial_window::{address_bytes_for, SYNC};
use warp11_runtime::RegisterWindow;

const DEFAULT_LISTEN: &str = "0.0.0.0:7411";
const WRITE_BIT: u8 = 0x80;
const STATUS_DONE: u8 = 0;
const STATUS_REFUSED: u8 = 1;

fn usage() -> ! {
    eprintln!("usage: warp11_forward --board <build-dir> [--listen <address:port>] [--port <tty>]");
    std::process::exit(2)
}

fn xor_of(bytes: &[u8]) -> u8 {
    bytes.iter().fold(0, |acc, b| acc ^ b)
}

fn reply(status: u8, value: Option<u32>) -> Vec<u8> {
    let mut body = vec![status];
    if let Some(value) = value {
        body.extend_from_slice(&value.to_le_bytes());
    }
    let mut frame = vec![SYNC];
    frame.extend_from_slice(&body);
    frame.push(xor_of(&body));
    frame
}

/// Serve one connection until it closes. Bytes before a sync are skipped,
/// as the fabric's own link skips them.
fn serve(mut stream: TcpStream, connection: &mut Connection, address_bytes: usize) -> std::io::Result<()> {
    stream.set_nodelay(true)?;

    loop {
        let mut first = [0u8; 1];
        if stream.read(&mut first)? == 0 {
            return Ok(());
        }
        if first[0] != SYNC {
            continue;
        }

        let mut address = vec![0u8; address_bytes];
        stream.read_exact(&mut address)?;
        let is_write = address[0] & WRITE_BIT != 0;
        let mut body = address.clone();

        if is_write {
            let mut data = [0u8; 4];
            stream.read_exact(&mut data)?;
            body.extend_from_slice(&data);
        }

        let mut check = [0u8; 1];
        stream.read_exact(&mut check)?;
        let word = (address[0] & !WRITE_BIT) as usize | if address_bytes > 1 { (address[1] as usize) << 7 } else { 0 };
        let offset = word * 4;

        let answer = if xor_of(&body) != check[0] {
            reply(STATUS_REFUSED, None)
        } else if is_write {
            let value = u32::from_le_bytes([body[address_bytes], body[address_bytes + 1], body[address_bytes + 2], body[address_bytes + 3]]);
            match connection.window.write32(offset, value) {
                Ok(()) => reply(STATUS_DONE, None),
                Err(_) => reply(STATUS_REFUSED, None),
            }
        } else {
            match connection.window.read32(offset) {
                Ok(value) => reply(STATUS_DONE, Some(value)),
                Err(_) => reply(STATUS_REFUSED, None),
            }
        };

        stream.write_all(&answer)?;
    }
}

fn run(board: &Path, listen: &str, port: Option<&Path>) -> Result<(), String> {
    let mut connection = Connection::board(board, port)?;
    let words = connection.seam.need("APERTURE_BYTES")? as usize / 4;
    let address_bytes = address_bytes_for(words);
    let listener = TcpListener::bind(listen).map_err(|e| format!("{listen}: {e}"))?;
    eprintln!("warp11_forward: {} on {listen}", connection.seam.source);

    for stream in listener.incoming() {
        let stream = stream.map_err(|e| format!("{listen}: {e}"))?;
        let peer = stream.peer_addr().map(|a| a.to_string()).unwrap_or_default();
        eprintln!("warp11_forward: {peer} connected");
        if let Err(e) = serve(stream, &mut connection, address_bytes) {
            eprintln!("warp11_forward: {peer}: {e}");
        }
        eprintln!("warp11_forward: {peer} gone");
    }
    Ok(())
}

fn main() {
    let mut args = std::env::args().skip(1);
    let mut board: Option<PathBuf> = None;
    let mut listen = DEFAULT_LISTEN.to_string();
    let mut port: Option<PathBuf> = None;

    while let Some(flag) = args.next() {
        let mut value = || args.next().unwrap_or_else(|| usage());
        match flag.as_str() {
            "--board" => board = Some(PathBuf::from(value())),
            "--listen" => listen = value(),
            "--port" => port = Some(PathBuf::from(value())),
            _ => usage(),
        }
    }

    if let Err(e) = run(&board.unwrap_or_else(|| usage()), &listen, port.as_deref()) {
        eprintln!("{e}");
        std::process::exit(1);
    }
}
