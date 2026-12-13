//! A method's signature (ECMA-335 II.23.2.1), read into what the recorder captures of each argument
//! and of the returned value. The recorder only needs to know which values are references, and
//! which of those are strings or arrays: the debug companion decodes the rest by the same signature,
//! with the module's metadata.

/// What is captured of one value.
#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub enum Capture {
    /// Its bytes as they are: a number, a pointer, a `ref`'s address, an unknown generic type.
    Raw,
    /// An object reference: its type and its identity.
    Reference,
    /// A string: its identity, length and first characters.
    String,
    /// A one-dimensional array: its type, identity and length.
    Array,
    /// A struct or an enum: its bytes, which the companion reads by its fields.
    Struct,
}

/// A method's signature, as captured.
#[derive(Clone, PartialEq, Eq, Debug)]
pub struct Plan {
    /// The arguments, `this` first when the method has one.
    pub arguments: Vec<Capture>,
    /// The returned value, None for `void`.
    pub returned: Option<Capture>,
}

// ELEMENT_TYPE_* (`corhdr.h`).
const VOID: u8 = 0x01;
const STRING: u8 = 0x0e;
const PTR: u8 = 0x0f;
const BYREF: u8 = 0x10;
const VALUETYPE: u8 = 0x11;
const CLASS: u8 = 0x12;
const VAR: u8 = 0x13;
const ARRAY: u8 = 0x14;
const GENERICINST: u8 = 0x15;
const TYPEDBYREF: u8 = 0x16;
const FNPTR: u8 = 0x1b;
const OBJECT: u8 = 0x1c;
const SZARRAY: u8 = 0x1d;
const MVAR: u8 = 0x1e;
const CMOD_REQD: u8 = 0x1f;
const CMOD_OPT: u8 = 0x20;
const SENTINEL: u8 = 0x41;
const PINNED: u8 = 0x45;

const HASTHIS: u8 = 0x20;
const EXPLICITTHIS: u8 = 0x40;
const GENERIC: u8 = 0x10;

/// Reads a method's signature. `this_is_value` says whether `this`, if the method has one, is a
/// struct's (passed as its address) rather than an object's. None for a signature it can't read.
pub fn plan(signature: &[u8], this_is_value: bool) -> Option<Plan> {
    let mut reader = Reader { bytes: signature, at: 0 };
    let convention = reader.byte()?;
    if convention & GENERIC != 0 {
        reader.number()?;
    }

    let count = reader.number()? as usize;
    let returned = reader.value()?;
    let mut arguments = Vec::with_capacity(count + 1);
    if convention & HASTHIS != 0 && convention & EXPLICITTHIS == 0 {
        arguments.push(if this_is_value { Capture::Raw } else { Capture::Reference });
    }

    for _ in 0..count {
        if reader.peek()? == SENTINEL {
            reader.byte()?;
        }

        arguments.push(reader.value()?.unwrap_or(Capture::Raw));
    }

    Some(Plan { arguments, returned })
}

struct Reader<'a> {
    bytes: &'a [u8],
    at: usize,
}

impl Reader<'_> {
    fn peek(&self) -> Option<u8> {
        self.bytes.get(self.at).copied()
    }

    fn byte(&mut self) -> Option<u8> {
        let b = self.peek()?;
        self.at += 1;
        Some(b)
    }

    /// A compressed unsigned integer (II.23.2).
    fn number(&mut self) -> Option<u32> {
        let first = self.byte()? as u32;
        if first & 0x80 == 0 {
            Some(first)
        } else if first & 0xc0 == 0x80 {
            Some(((first & 0x3f) << 8) | self.byte()? as u32)
        } else if first & 0xe0 == 0xc0 {
            let rest = [self.byte()?, self.byte()?, self.byte()?];
            Some(
                ((first & 0x1f) << 24)
                    | ((rest[0] as u32) << 16)
                    | ((rest[1] as u32) << 8)
                    | rest[2] as u32,
            )
        } else {
            None
        }
    }

    /// A value's type; None for `void`.
    fn value(&mut self) -> Option<Option<Capture>> {
        let mut element = self.byte()?;
        while matches!(element, CMOD_REQD | CMOD_OPT | PINNED) {
            if element != PINNED {
                self.number()?;
            }

            element = self.byte()?;
        }

        Some(Some(match element {
            VOID => return Some(None),
            STRING => Capture::String,
            CLASS => {
                self.number()?;
                Capture::Reference
            }
            OBJECT => Capture::Reference,
            VALUETYPE => {
                self.number()?;
                Capture::Struct
            }
            TYPEDBYREF => Capture::Struct,
            PTR | BYREF => {
                self.value()?;
                Capture::Raw
            }
            VAR | MVAR => {
                self.number()?;
                Capture::Raw
            }
            SZARRAY => {
                self.value()?;
                Capture::Array
            }
            ARRAY => {
                self.value()?;
                self.number()?; // the rank
                for _ in 0..2 {
                    // the sizes, then the lower bounds
                    let count = self.number()?;
                    for _ in 0..count {
                        self.number()?;
                    }
                }

                Capture::Reference
            }
            GENERICINST => {
                let kind = self.byte()?;
                self.number()?;
                let count = self.number()?;
                for _ in 0..count {
                    self.value()?;
                }

                if kind == VALUETYPE {
                    Capture::Struct
                } else {
                    Capture::Reference
                }
            }
            FNPTR => {
                // A method signature of its own.
                let convention = self.byte()?;
                if convention & GENERIC != 0 {
                    self.number()?;
                }

                let count = self.number()?;
                self.value()?;
                for _ in 0..count {
                    if self.peek()? == SENTINEL {
                        self.byte()?;
                    }

                    self.value()?;
                }

                Capture::Raw
            }
            // The primitives (BOOLEAN to R8, I, U).
            0x02..=0x0d | 0x18 | 0x19 => Capture::Raw,
            _ => return None,
        }))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_static_method_of_two_ints_returning_an_int() {
        // static int Add(int, int)
        let plan = plan(&[0x00, 0x02, 0x08, 0x08, 0x08], false).unwrap();
        assert_eq!(plan.arguments, vec![Capture::Raw, Capture::Raw]);
        assert_eq!(plan.returned, Some(Capture::Raw));
    }

    #[test]
    fn an_instance_method_has_this_first_and_void_returns_nothing() {
        // instance void M(string, object[], List<int>)
        let plan = plan(&[0x20, 0x03, 0x01, 0x0e, 0x1d, 0x1c, 0x15, 0x12, 0x09, 0x01, 0x08], false)
            .unwrap();
        assert_eq!(
            plan.arguments,
            vec![Capture::Reference, Capture::String, Capture::Array, Capture::Reference]
        );
        assert_eq!(plan.returned, None);
    }

    #[test]
    fn a_structs_method_has_its_this_as_an_address() {
        let plan = plan(&[0x20, 0x00, 0x08], true).unwrap();
        assert_eq!(plan.arguments, vec![Capture::Raw]);
    }

    #[test]
    fn structs_refs_generics_and_modifiers() {
        // static ValueTuple<int,int> M<T>(ref Point, T, in Quad (modreq), KeyValuePair<string,int>)
        let signature = [
            0x10, 0x01, 0x04, // generic, one type parameter, four arguments
            0x15, 0x11, 0x0d, 0x02, 0x08, 0x08, // returns ValueTuple<int, int>
            0x10, 0x11, 0x09, // ref Point
            0x1e, 0x00, // T
            0x1f, 0x21, 0x10, 0x11, 0x0d, // modreq(InAttribute) ref Quad
            0x15, 0x11, 0x31, 0x02, 0x0e, 0x08, // KeyValuePair<string, int>
        ];
        let plan = plan(&signature, false).unwrap();
        assert_eq!(plan.arguments, vec![Capture::Raw, Capture::Raw, Capture::Raw, Capture::Struct]);
        assert_eq!(plan.returned, Some(Capture::Struct));
    }

    #[test]
    fn a_two_byte_token_and_a_multidimensional_array() {
        // static void M(Contoso.Order (TypeRef 0x2c4), int[,])
        let plan = plan(&[0x00, 0x02, 0x01, 0x12, 0x8b, 0x11, 0x14, 0x08, 0x02, 0x00, 0x00], false)
            .unwrap();
        assert_eq!(plan.arguments, vec![Capture::Reference, Capture::Reference]);
    }

    #[test]
    fn a_signature_cut_short_is_none() {
        assert_eq!(plan(&[0x00, 0x02, 0x08, 0x08], false), None);
    }
}
