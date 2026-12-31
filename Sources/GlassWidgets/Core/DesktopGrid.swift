import CoreGraphics
import Foundation

/// How Clean Up lines widgets up.
enum Arrangement: String, CaseIterable {
    /// Each widget goes to the free spot nearest where it is, like Clean Up in the Finder.
    case nearest
    /// One balanced block in the middle of the screen.
    case centered
    case left, right

    var title: String {
        switch self {
        case .nearest: return "Clean Up"
        case .centered: return "Centered"
        case .left: return "Left side"
        case .right: return "Right side"
        }
    }
}

/// The invisible grid on one screen. Cells are one small widget; a medium one takes two across.
/// The grid sits in the middle of the screen, so the margins match on both sides.
/// Coordinates are AppKit's (y grows upward); rows count down from the top.
struct DesktopGrid: Equatable {
    struct Cell: Hashable { var column: Int; var row: Int }
    struct Item<ID: Hashable> { var id: ID; var columns: Int; var frame: CGRect }

    static let step = WidgetSize.unit + WidgetSize.gap
    let columns: Int
    let rows: Int
    private let left: CGFloat
    private let top: CGFloat

    /// `visible` is the screen without the menu bar and the Dock.
    init(visible: CGRect, margin: CGFloat = 16) {
        let area = visible.insetBy(dx: margin, dy: margin)
        let gap = WidgetSize.gap, step = Self.step
        columns = max(1, Int((area.width + gap) / step))
        rows = max(1, Int((area.height + gap) / step))
        left = (area.midX - (CGFloat(columns) * step - gap) / 2).rounded()
        top = (area.midY + (CGFloat(rows) * step - gap) / 2).rounded()
    }

    func frame(_ cell: Cell, columns span: Int) -> CGRect {
        let w = CGFloat(span) * Self.step - WidgetSize.gap
        return CGRect(x: left + CGFloat(cell.column) * Self.step, y: top - CGFloat(cell.row) * Self.step - WidgetSize.unit,
                      width: w, height: WidgetSize.unit)
    }

    static func covered(_ cell: Cell, _ span: Int) -> [Cell] {
        (0..<span).map { Cell(column: cell.column + $0, row: cell.row) }
    }

    private func fits(_ cell: Cell, _ span: Int, _ taken: Set<Cell>) -> Bool {
        cell.column >= 0 && cell.row >= 0 && cell.row < rows && cell.column + span <= columns
            && Self.covered(cell, span).allSatisfy { !taken.contains($0) }
    }

    /// Cells that frames already cover, even partly.
    func taken(by frames: [CGRect]) -> Set<Cell> {
        var out = Set<Cell>()
        for r in 0..<rows { for c in 0..<columns {
            let cell = Cell(column: c, row: r)
            if frames.contains(where: { $0.intersects(frame(cell, columns: 1)) }) { out.insert(cell) }
        } }
        return out
    }

    /// The free spot closest to `frame`, or nil when the screen is full.
    func nearest(to frame: CGRect, columns span: Int, taken: Set<Cell>) -> Cell? {
        var best: (cell: Cell, distance: CGFloat)?
        for r in 0..<rows { for c in 0..<columns {
            let cell = Cell(column: c, row: r)
            guard fits(cell, span, taken) else { continue }
            let f = self.frame(cell, columns: span)
            let d = pow(f.minX - frame.minX, 2) + pow(f.maxY - frame.maxY, 2)
            if best == nil || d < best!.distance - 0.5 { best = (cell, d) }
        } }
        return best?.cell
    }

    /// The first free spot, from the top of the side `arrangement` names.
    func firstFree(columns span: Int, from side: Arrangement = .right, taken: Set<Cell>) -> Cell? {
        let starts = Array(0...max(0, columns - span))
        for c in side == .left ? starts : starts.reversed() {
            for r in 0..<rows where fits(Cell(column: c, row: r), span, taken) { return Cell(column: c, row: r) }
        }
        return nil
    }

    /// Where every item goes. Items there's no room for are left out.
    func place<ID: Hashable>(_ items: [Item<ID>], _ arrangement: Arrangement, taken: Set<Cell> = []) -> [ID: Cell] {
        var taken = taken
        var out: [ID: Cell] = [:]
        func put(_ item: Item<ID>, _ cell: Cell) {
            out[item.id] = cell
            taken.formUnion(Self.covered(cell, item.columns))
        }
        switch arrangement {
        case .nearest:
            // Wide ones first (they're harder to fit), then whichever is already closest to its spot.
            func off(_ i: Item<ID>) -> CGFloat {
                nearest(to: i.frame, columns: i.columns, taken: []).map {
                    let f = frame($0, columns: i.columns)
                    return abs(f.minX - i.frame.minX) + abs(f.maxY - i.frame.maxY)
                } ?? 0
            }
            let order = items.map { ($0, off($0)) }.sorted { ($1.0.columns, $0.1) < ($0.0.columns, $1.1) }
            for (item, _) in order {
                if let cell = nearest(to: item.frame, columns: item.columns, taken: taken) { put(item, cell) }
            }
        case .left, .right:
            // Columns two cells wide; small widgets pair up, so there are no holes in the middle.
            var bricks: [[Item<ID>]] = []
            var single: Int?
            for item in items {
                if item.columns >= 2 { bricks.append([item]) }
                else if let s = single { bricks[s].append(item); single = nil }
                else { bricks.append([item]); single = bricks.count - 1 }
            }
            // One left on its own goes last.
            if let s = single { bricks.append(bricks.remove(at: s)) }
            var i = 0
            outer: for band in 0..<(columns / 2) {
                let c = arrangement == .left ? band * 2 : columns - 2 - band * 2
                for r in 0..<rows {
                    guard i < bricks.count else { break outer }
                    let cells = [Cell(column: c, row: r), Cell(column: c + 1, row: r)]
                    guard cells.allSatisfy({ !taken.contains($0) }) else { continue }
                    let brick = bricks[i]
                    if brick.count == 1, brick[0].columns == 1 {
                        put(brick[0], arrangement == .left ? cells[0] : cells[1])
                    } else {
                        for (k, item) in brick.enumerated() { put(item, cells[k]) }
                    }
                    i += 1
                }
            }
            for item in bricks.dropFirst(i).joined() {
                if let cell = firstFree(columns: item.columns, from: arrangement, taken: taken) { put(item, cell) }
            }
        case .centered:
            if taken.isEmpty, let rowsOfItems = balancedRows(items) {
                let firstRow = (rows - rowsOfItems.count) / 2
                for (r, line) in rowsOfItems.enumerated() {
                    var c = (columns - line.reduce(0) { $0 + $1.columns }) / 2
                    for item in line {
                        put(item, Cell(column: c, row: firstRow + r))
                        c += item.columns
                    }
                }
            } else {
                let middle = CGRect(x: frame(Cell(column: columns / 2, row: rows / 2), columns: 1).minX,
                                    y: frame(Cell(column: 0, row: rows / 2), columns: 1).minY, width: WidgetSize.unit, height: WidgetSize.unit)
                for item in items.sorted(by: { $0.columns > $1.columns }) {
                    if let cell = nearest(to: middle, columns: item.columns, taken: taken) { put(item, cell) }
                }
            }
        }
        return out
    }

    /// Splits items into rows that are each centered on the grid: every row's width is odd when the
    /// screen has an odd number of columns, and even when it's even, so no row sits half a cell off.
    /// Of the ways that work, picks the one closest to a neat wide rectangle.
    private func balancedRows<ID: Hashable>(_ items: [Item<ID>]) -> [[Item<ID>]]? {
        let cells = items.reduce(0) { $0 + $1.columns }
        guard cells > 0, cells <= columns * rows else { return nil }
        let wide = items.filter { $0.columns == 2 }, small = items.filter { $0.columns == 1 }
        let odd = columns % 2 == 1
        var best: (rows: [[Item<ID>]], score: Double)?
        for count in 1...rows {
            var widths = [Int](repeating: odd ? 1 : 2, count: count)
            var rest = cells - widths.reduce(0, +)
            // With an even grid and an odd number of cells, one row has to be a cell short.
            let short = !odd && cells % 2 == 1
            if short { rest += 1 }
            guard rest >= 0, rest % 2 == 0 else { continue }
            var i = 0
            while rest > 0 {
                guard widths.contains(where: { $0 + 2 <= columns }) else { break }
                if widths[i % count] + 2 <= columns { widths[i % count] += 2; rest -= 2 }
                i += 1
            }
            guard rest == 0 else { continue }
            if short { widths[count - 1] -= 1 }
            // Every odd row needs a small widget of its own.
            let singles = widths.filter { $0 % 2 == 1 }.count
            guard small.count >= singles else { continue }
            var wides = wide[...], smalls = small[...]
            var lines: [[Item<ID>]] = []
            for (r, w) in widths.enumerated() {
                var left = w
                var line: [Item<ID>] = []
                // Spread the wide ones over the rows still to come.
                let share = Int((Double(wides.count) / Double(count - r)).rounded(.up))
                while line.count < share, left >= 2, let next = wides.popFirst() { line.append(next); left -= 2 }
                let owed = widths[(r + 1)...].filter { $0 % 2 == 1 }.count
                while left > 0, smalls.count > owed, let next = smalls.popFirst() { line.append(next); left -= 1 }
                while left >= 2, let next = wides.popFirst() { line.append(next); left -= 2 }
                guard left == 0 else { line = []; break }
                // Alternate which side the wide ones sit on, so the seams don't line up like a wall.
                lines.append(r % 2 == 0 ? line : line.reversed())
            }
            guard lines.count == count, wides.isEmpty, smalls.isEmpty else { continue }
            let longest = Double(widths.max()!), uneven = Double(widths.max()! - widths.min()!)
            let score = abs(log(longest / Double(count) / 1.6)) + uneven * 0.35
            if best == nil || score < best!.score { best = (lines, score) }
        }
        return best?.rows
    }
}

#if DEBUG
/// `GlassWidgets --grid-selftest` checks every arrangement for many widget mixes and screens.
enum GridSelfTest {
    static func runIfRequested() {
        guard CommandLine.arguments.contains("--grid-selftest") else { return }
        var failures = 0, runs = 0, symmetric = 0, centeredRuns = 0
        func check(_ ok: Bool, _ what: @autoclosure () -> String) { if !ok { failures += 1; if failures < 20 { print("FAIL", what()) } } }
        let screens = [CGRect(x: 0, y: 70, width: 1512, height: 875), CGRect(x: 0, y: 0, width: 1920, height: 1055),
                       CGRect(x: -2560, y: 200, width: 2560, height: 1415), CGRect(x: 0, y: 0, width: 1280, height: 690), CGRect(x: 0, y: 0, width: 500, height: 400)]
        var seed: UInt64 = 7
        func random(_ n: Int) -> Int { seed = seed &* 6364136223846793005 &+ 1442695040888963407; return Int((seed >> 33) % UInt64(n)) }
        for screen in screens {
            let grid = DesktopGrid(visible: screen)
            let l = grid.frame(.init(column: 0, row: 0), columns: 1), r = grid.frame(.init(column: grid.columns - 1, row: grid.rows - 1), columns: 1)
            check(abs((l.minX - screen.minX) - (screen.maxX - r.maxX)) <= 2, "side margins differ on \(screen)")
            check(screen.contains(l) && screen.contains(r), "grid leaves the screen \(screen)")
            for smalls in 0...12 { for wides in 0...9 where smalls + wides > 0 {
                var items: [DesktopGrid.Item<Int>] = []
                for i in 0..<(smalls + wides) {
                    let span = i < smalls ? 1 : 2
                    items.append(.init(id: i, columns: span, frame: CGRect(x: screen.minX + CGFloat(random(Int(screen.width))),
                                                                          y: screen.minY + CGFloat(random(Int(screen.height))),
                                                                          width: CGFloat(span) * DesktopGrid.step - WidgetSize.gap, height: WidgetSize.unit)))
                }
                let need = smalls + 2 * wides
                for mode in Arrangement.allCases {
                    runs += 1
                    let placed = grid.place(items, mode)
                    var used = Set<DesktopGrid.Cell>()
                    for item in items {
                        guard let cell = placed[item.id] else { continue }
                        for c in DesktopGrid.covered(cell, item.columns) {
                            check(used.insert(c).inserted, "\(mode) overlap \(smalls)s \(wides)w")
                            check(c.column < grid.columns && c.row < grid.rows && c.column >= 0 && c.row >= 0, "\(mode) off grid")
                        }
                    }
                    // Half-full screens always have room for everything.
                    if grid.columns >= 2, need * 2 <= (grid.columns / 2) * 2 * grid.rows {
                        check(placed.count == items.count, "\(mode) left some out: \(placed.count)/\(items.count) on \(grid.columns)x\(grid.rows)")
                    }
                    if mode == .nearest {
                        // Cleaning up a clean desktop moves nothing.
                        let settled = items.compactMap { i in placed[i.id].map { DesktopGrid.Item(id: i.id, columns: i.columns, frame: grid.frame($0, columns: i.columns)) } }
                        check(grid.place(settled, .nearest) == placed.filter { _ in true }, "nearest isn't stable")
                    }
                    if mode == .centered, placed.count == items.count, smalls >= 4 {
                        centeredRuns += 1
                        let rows = Dictionary(grouping: used, by: \.row).values.map { $0.map(\.column) }
                        if rows.allSatisfy({ $0.min()! == grid.columns - 1 - $0.max()! }) { symmetric += 1 }
                    }
                }
            } }
        }
        print("grid selftest: \(runs) layouts, \(failures) failures, \(symmetric)/\(centeredRuns) centered layouts mirror exactly")
        exit(failures == 0 ? 0 : 1)
    }
}
#endif
