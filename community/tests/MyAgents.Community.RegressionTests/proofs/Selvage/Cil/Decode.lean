import Selvage.Cil.Semantics
import Selvage.Cil.Paths

/-!
# Decoder of method bodies (ADR-04)

`decode` reads the bytes of a method body as the extractor copied them out of the assembly:
the method header, tiny or fat (ECMA-335 Partition II, section 25.4), followed by the IL stream.
It accepts only what the profile describes and returns `none` for everything else: a fat header
with further sections (exception handlers) or a local signature, a code size that does not match
the bytes, or an opcode outside the profile (opcode values after Partition III). Branch targets
are byte offsets relative to the start of the next instruction.
-/

namespace Selvage.Cil

/-- A signed 8-bit operand. -/
def int8 (b : Nat) : Int := if b < 128 then b else (b : Int) - 256

/-- An unsigned little-endian number. -/
def uLE : List Nat → Nat
  | [] => 0
  | b :: rest => b + 256 * uLE rest

/-- A signed little-endian 32-bit operand. -/
def int32LE (bytes : List Nat) : Int :=
  let u := uLE bytes
  if u < 2 ^ 31 then u else (u : Int) - 2 ^ 32

def jump (next : Nat) (delta : Int) : Option Nat :=
  if 0 ≤ (next : Int) + delta then some ((next : Int) + delta).toNat else none

def shortBranch (k : Nat → Instr) (off d : Nat) (rest : List Nat) : Option (Instr × Nat × List Nat) :=
  (jump (off + 2) (int8 d)).map fun t => (k t, off + 2, rest)

def longBranch (k : Nat → Instr) (off b0 b1 b2 b3 : Nat) (rest : List Nat) : Option (Instr × Nat × List Nat) :=
  (jump (off + 5) (int32LE [b0, b1, b2, b3])).map fun t => (k t, off + 5, rest)

/-- One instruction at byte offset `off` (ECMA-335 Partition III). Returns the instruction, the
    offset of the next one and the remaining bytes; `none` for an opcode outside the profile. -/
def decodeOne (off : Nat) : List Nat → Option (Instr × Nat × List Nat)
  | 0x00 :: r => some (.nop, off + 1, r)
  | 0x02 :: r => some (.ldarg 0, off + 1, r)
  | 0x03 :: r => some (.ldarg 1, off + 1, r)
  | 0x04 :: r => some (.ldarg 2, off + 1, r)
  | 0x05 :: r => some (.ldarg 3, off + 1, r)
  | 0x0E :: i :: r => some (.ldarg i, off + 2, r)
  | 0x15 :: r => some (.ldcI4 (BitVec.ofInt 32 (-1)), off + 1, r)
  | 0x16 :: r => some (.ldcI4 0, off + 1, r)
  | 0x17 :: r => some (.ldcI4 1, off + 1, r)
  | 0x18 :: r => some (.ldcI4 2, off + 1, r)
  | 0x19 :: r => some (.ldcI4 3, off + 1, r)
  | 0x1A :: r => some (.ldcI4 4, off + 1, r)
  | 0x1B :: r => some (.ldcI4 5, off + 1, r)
  | 0x1C :: r => some (.ldcI4 6, off + 1, r)
  | 0x1D :: r => some (.ldcI4 7, off + 1, r)
  | 0x1E :: r => some (.ldcI4 8, off + 1, r)
  | 0x1F :: b :: r => some (.ldcI4 (BitVec.ofInt 32 (int8 b)), off + 2, r)
  | 0x20 :: b0 :: b1 :: b2 :: b3 :: r => some (.ldcI4 (BitVec.ofNat 32 (uLE [b0, b1, b2, b3])), off + 5, r)
  | 0x21 :: b0 :: b1 :: b2 :: b3 :: b4 :: b5 :: b6 :: b7 :: r =>
    some (.ldcI8 (BitVec.ofNat 64 (uLE [b0, b1, b2, b3, b4, b5, b6, b7])), off + 9, r)
  | 0x25 :: r => some (.dup, off + 1, r)
  | 0x26 :: r => some (.pop, off + 1, r)
  | 0x2A :: r => some (.ret, off + 1, r)
  | 0x2B :: d :: r => shortBranch .br off d r
  | 0x2C :: d :: r => shortBranch .brfalse off d r
  | 0x2D :: d :: r => shortBranch .brtrue off d r
  | 0x2E :: d :: r => shortBranch (.bcmp .eq) off d r
  | 0x2F :: d :: r => shortBranch (.bcmp .ge) off d r
  | 0x30 :: d :: r => shortBranch (.bcmp .gt) off d r
  | 0x31 :: d :: r => shortBranch (.bcmp .le) off d r
  | 0x32 :: d :: r => shortBranch (.bcmp .lt) off d r
  | 0x33 :: d :: r => shortBranch (.bcmp .ne) off d r
  | 0x38 :: b0 :: b1 :: b2 :: b3 :: r => longBranch .br off b0 b1 b2 b3 r
  | 0x39 :: b0 :: b1 :: b2 :: b3 :: r => longBranch .brfalse off b0 b1 b2 b3 r
  | 0x3A :: b0 :: b1 :: b2 :: b3 :: r => longBranch .brtrue off b0 b1 b2 b3 r
  | 0x3B :: b0 :: b1 :: b2 :: b3 :: r => longBranch (.bcmp .eq) off b0 b1 b2 b3 r
  | 0x3C :: b0 :: b1 :: b2 :: b3 :: r => longBranch (.bcmp .ge) off b0 b1 b2 b3 r
  | 0x3D :: b0 :: b1 :: b2 :: b3 :: r => longBranch (.bcmp .gt) off b0 b1 b2 b3 r
  | 0x3E :: b0 :: b1 :: b2 :: b3 :: r => longBranch (.bcmp .le) off b0 b1 b2 b3 r
  | 0x3F :: b0 :: b1 :: b2 :: b3 :: r => longBranch (.bcmp .lt) off b0 b1 b2 b3 r
  | 0x40 :: b0 :: b1 :: b2 :: b3 :: r => longBranch (.bcmp .ne) off b0 b1 b2 b3 r
  | 0x58 :: r => some (.binop .add, off + 1, r)
  | 0x59 :: r => some (.binop .sub, off + 1, r)
  | 0x5A :: r => some (.binop .mul, off + 1, r)
  | 0x5F :: r => some (.binop .and, off + 1, r)
  | 0x60 :: r => some (.binop .or, off + 1, r)
  | 0x61 :: r => some (.binop .xor, off + 1, r)
  | 0x6A :: r => some (.convI8, off + 1, r)
  | 0xD6 :: r => some (.binop .addOvf, off + 1, r)
  | 0xD8 :: r => some (.binop .mulOvf, off + 1, r)
  | 0xDA :: r => some (.binop .subOvf, off + 1, r)
  | 0xFE :: 0x01 :: r => some (.binop .ceq, off + 2, r)
  | 0xFE :: 0x02 :: r => some (.binop .cgt, off + 2, r)
  | 0xFE :: 0x04 :: r => some (.binop .clt, off + 2, r)
  | _ => none

/-- All instructions of a code block. The fuel is the number of bytes: every instruction takes at least one. -/
def decodeCode : Nat → Nat → List Nat → Option (List (Nat × Instr × Nat))
  | _, _, [] => some []
  | 0, _, _ :: _ => none
  | fuel + 1, off, bytes@(_ :: _) => do
    let (i, next, rest) ← decodeOne off bytes
    let tail ← decodeCode fuel next rest
    pure ((off, i, next) :: tail)

/-- A method body with its header (ECMA-335 II.25.4). Tiny header: max stack 8, no locals and
    no exception handling. Fat header: only without further sections and without a local signature. -/
def decode (body : List Nat) : Option Method :=
  if body.all (· < 256) then
    match body with
    | h :: code =>
      if h % 4 = 2 then
        if code.length = h / 4 then (decodeCode code.length 0 code).map fun c => { maxStack := 8, code := c } else none
      else if h % 4 = 3 then
        match code with
        | f1 :: s0 :: s1 :: c0 :: c1 :: c2 :: c3 :: t0 :: t1 :: t2 :: t3 :: il =>
          let flags := h + 256 * (f1 % 16)
          if f1 / 16 = 3 ∧ flags % 16 = 3 ∧ (flags / 8) % 2 = 0 ∧ uLE [t0, t1, t2, t3] = 0 ∧ il.length = uLE [c0, c1, c2, c3] then
            (decodeCode il.length 0 il).map fun c => { maxStack := uLE [s0, s1], code := c }
          else none
        | _ => none
      else none
    | [] => none
  else none

/-- The rule holds for the method body: the bytes decode within the profile, every path of the decoded
    method is valid code for the types of the contract, and the method satisfies the contract. This is the statement a generated proof establishes; it names
    the bytes the extractor copied out of the assembly, not the source text. -/
def Obligation (contract : Selvage.Contract) (body : List Nat) : Prop :=
  ∃ m, decode body = some m ∧ Valid contract.params contract.returns m ∧ Holds contract m

end Selvage.Cil
