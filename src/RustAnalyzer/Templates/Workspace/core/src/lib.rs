pub fn greeting() -> &'static str {
    "Hello from the Rust workspace!"
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn greeting_is_not_empty() {
        assert!(!greeting().is_empty());
    }
}
