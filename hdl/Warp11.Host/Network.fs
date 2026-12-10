/// A design's register map over a network connection: the host end of the
/// Rust `warp11_forward`, which runs on a board whose registers only its own
/// operating system can reach and answers the register protocol on a
/// socket. The frames are `SerialFrame`'s, so a client written against
/// `AxiLiteClient` cannot tell this from a serial port or the simulator.
///
///     use link = Network.openForMap "192.168.1.20" Network.defaultPort top.map
///     link.Client.read32 offset
module Warp11.Host.Network

open System
open System.Net.Sockets
open Warp11
open Warp11.SerialRegMap
open Warp11.SimUart

/// The port `warp11_forward` listens on unless told another.
let defaultPort = 7411

/// How long a reply may take: the network's own time, not the fabric's.
let defaultReplyTimeout = TimeSpan.FromSeconds 2.0

/// A connection to `warp11_forward` on `host`, for a map needing
/// `addressBytes` address bytes.
type NetworkLink(host: string, port: int, addressBytes: int, replyTimeout: TimeSpan) =
    let client = new TcpClient()
    let gate = obj ()

    do
        client.NoDelay <- true
        client.ReceiveTimeout <- int replyTimeout.TotalMilliseconds
        client.SendTimeout <- int replyTimeout.TotalMilliseconds
        client.Connect(host, port)

    let stream = client.GetStream()

    let readBytes (n: int) : byte list =
        let buffer = Array.zeroCreate<byte> n

        try
            stream.ReadExactly(buffer, 0, n)
        with
        | :? IO.IOException
        | :? IO.EndOfStreamException -> failwith $"register map at {host}:%d{port}: no reply within {replyTimeout.TotalMilliseconds} ms"

        List.ofArray buffer

    let refused = 1uy

    let exchange (isRead: bool) (request: byte list) =
        lock gate (fun () ->
            let bytes = Array.ofList request
            stream.Write(bytes, 0, bytes.Length)

            match readBytes 2 with
            | [ first; status ] when first = SerialFrame.sync && status = refused ->
                readBytes 1 |> ignore
                failwith $"register map at {host}:%d{port}: the board refused the request"
            | head ->
                match SerialFrame.parse isRead (head @ readBytes (SerialFrame.replyLength isRead - 2)) with
                | Ok value -> value
                | Error why -> failwith $"register map at {host}:%d{port}: {why}")

    /// The register map, by byte offset, as over AXI-Lite.
    member _.Client: AxiLiteClient =
        { read32 = fun offset -> exchange true (SerialFrame.readWide addressBytes (int (offset >>> 2))) |> Option.get
          write32 = fun offset value -> exchange false (SerialFrame.writeWide addressBytes (int (offset >>> 2)) value) |> ignore }

    member _.Host = host
    member _.Port = port

    interface IDisposable with
        member _.Dispose() = client.Dispose()

/// A link to a particular map: the frame's shape follows from the map's
/// width.
let openForMap (host: string) (port: int) (m: RegMap) : NetworkLink =
    new NetworkLink(host, port, serialAddressBytes (m.apertureAddrWidth - 2), defaultReplyTimeout)
