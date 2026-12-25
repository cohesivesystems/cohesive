//! Standalone renderer benchmark. Run through sql.py to apply this identical
//! harness to both revisions. Neither build links the host or a database.
mod sql;
use sql::*;
use std::hint::black_box;

#[cfg(count)]
mod allocations {
    use std::alloc::{GlobalAlloc, Layout, System};
    use std::sync::atomic::{AtomicUsize, Ordering::Relaxed};

    static ALLOC: AtomicUsize = AtomicUsize::new(0);
    static GROW: AtomicUsize = AtomicUsize::new(0);
    struct Counter;
    // SAFETY: every operation delegates unchanged to the system allocator.
    // Only the single-threaded counting executable installs this wrapper.
    unsafe impl GlobalAlloc for Counter {
        unsafe fn alloc(&self, layout: Layout) -> *mut u8 {
            ALLOC.fetch_add(1, Relaxed);
            unsafe { System.alloc(layout) }
        }
        unsafe fn dealloc(&self, ptr: *mut u8, layout: Layout) {
            unsafe { System.dealloc(ptr, layout) }
        }
        unsafe fn realloc(&self, ptr: *mut u8, layout: Layout, size: usize) -> *mut u8 {
            GROW.fetch_add(1, Relaxed);
            unsafe { System.realloc(ptr, layout, size) }
        }
    }
    #[global_allocator]
    static COUNTER: Counter = Counter;
    pub fn snapshot() -> (usize, usize) {
        (ALLOC.load(Relaxed), GROW.load(Relaxed))
    }
}

fn bench(name: &str, iterations: usize, run: impl Fn() -> Template) {
    let sample = run();
    #[cfg(count)]
    {
        let _ = iterations;
        let (a, b) = allocations::snapshot();
        drop(black_box(run()));
        let (c, d) = allocations::snapshot();
        // Compare complete SQL bytes and parameter order outside the measurement.
        println!(
            "{name}\t{}\t{}\t{:?}\t{:?}",
            c - a,
            d - b,
            sample.text(),
            sample.parameters()
        );
    }
    #[cfg(not(count))]
    {
        drop(sample);
        for _ in 0..100 {
            drop(black_box(run()));
        }
        let mut times = [0.; 9];
        for t in &mut times {
            let start = std::time::Instant::now();
            for _ in 0..iterations {
                drop(black_box(run()));
            }
            *t = start.elapsed().as_secs_f64() * 1e6 / iterations as f64;
        }
        times.sort_by(f64::total_cmp);
        println!("{name}\t{}", times[times.len() / 2]);
    }
}

fn demand() -> Select {
    Select::from(Table::new("order_lines").alias("l"))
        .column(col("l", "sku"))
        .project("quantity", Expr::Sum(Box::new(col("l", "quantity"))))
        .filter(col("l", "order_id").binary_text().eq(param("order")))
        .group_by(col("l", "sku"))
}

fn edit() -> Mutation {
    Mutation::Update {
        returning: vec![],
        table: Table::new("loads").in_schema("main").alias("t"),
        set: vec![
            ("lane".into(), param("lane")),
            ("dispatch_note".into(), param("dispatchNote")),
        ],
        from: vec![],
        filter: col("t", "id").binary_text().eq(param("id")),
    }
}

fn main() {
    let query = demand();
    let update = edit();
    bench("demand build+render", 20000, || {
        black_box(demand()).compile(Dialect::Postgres).unwrap()
    });
    bench("demand render", 20000, || {
        black_box(&query).compile(Dialect::Postgres).unwrap()
    });
    bench("edit build+render", 20000, || {
        black_box(edit()).compile(Dialect::Sqlite, &[]).unwrap()
    });
    bench("edit render", 20000, || {
        black_box(&update).compile(Dialect::Sqlite, &[]).unwrap()
    });
    for n in [64, 256, 1024] {
        for distinct in [true, false] {
            let many = (0..n).fold(Select::from(Table::new("sample")), |q, i| {
                q.column(param(&format!("p{:04}", if distinct { i } else { 0 })))
            });
            let mode = if distinct { "distinct" } else { "repeated" };
            bench(&format!("{n} {mode}"), 40000 / n, || {
                black_box(&many).compile(Dialect::Postgres).unwrap()
            });
        }
    }
}
