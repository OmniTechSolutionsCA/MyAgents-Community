import Selvage.Expr

/-!
# Bitwise operations as arithmetic

`omega` knows sums and division by constants, not bits. `or`, `xor` and `not` follow from `and`; `and` with a constant is a sum of
digits (`maskInt`). Proven here for `Selvage.bitAnd` and its siblings, which name the operation on numbers. Nothing in this file is trusted.
-/

namespace Selvage.Program
open Selvage

/-- What 65 bits hold: every signed and every unsigned 64-bit number. -/
def In65 (n : Int) : Prop := -2 ^ 64 ≤ n ∧ n < 2 ^ 64

theorem in65_bits (x : BitVec 65) : In65 x.toInt := by
  have h1 := BitVec.le_toInt x; have h2 := BitVec.toInt_lt (x := x); unfold In65; omega
theorem toInt_ofInt65 {n : Int} (h : In65 n) : (BitVec.ofInt 65 n).toInt = n := by
  unfold In65 at h; rw [BitVec.toInt_ofInt]; simp only [Int.bmod_def]; omega

theorem nat_or_add_and (a b : Nat) : (a ||| b) + (a &&& b) = a + b := by
  induction a using Nat.strongRecOn generalizing b with
  | _ a ih =>
    by_cases h : a = 0
    · subst h; simp
    · have := ih (a / 2) (by omega) (b / 2)
      have e1 := Nat.div_add_mod (a ||| b) 2
      have e2 := Nat.div_add_mod (a &&& b) 2
      have o1 : (a ||| b) / 2 = a / 2 ||| b / 2 := Nat.or_div_two
      have o2 : (a &&& b) / 2 = a / 2 &&& b / 2 := Nat.and_div_two
      have m1 : (a ||| b) % 2 + (a &&& b) % 2 = a % 2 + b % 2 := by
        have h1 := Nat.or_mod_two_pow (a := a) (b := b) (n := 1)
        have h2 := Nat.and_mod_two_pow (a := a) (b := b) (n := 1)
        simp only [Nat.pow_one] at h1 h2
        rw [h1, h2]
        rcases Nat.mod_two_eq_zero_or_one a with x | x <;> rcases Nat.mod_two_eq_zero_or_one b with y | y <;> simp [x, y]
      omega

theorem bits_or (x y : BitVec 65) : (x ||| y).toInt = x.toInt + y.toInt - (x &&& y).toInt := by
  have h := nat_or_add_and x.toNat y.toNat
  have m1 : (x ||| y).msb = (x.msb || y.msb) := BitVec.msb_or
  have m2 : (x &&& y).msb = (x.msb && y.msb) := BitVec.msb_and
  simp only [BitVec.toInt_eq_msb_cond, m1, m2, BitVec.toNat_or, BitVec.toNat_and]
  cases x.msb <;> cases y.msb <;> simp <;> omega

theorem bits_split (x y : BitVec 65) : (x &&& ~~~y).toInt = x.toInt - (x &&& y).toInt := by
  have h := bits_or (x &&& y) (x &&& ~~~y)
  have e1 : x &&& y ||| x &&& ~~~y = x := by ext i hi; simp; cases x[i] <;> cases y[i] <;> rfl
  have e2 : x &&& y &&& (x &&& ~~~y) = 0#65 := by ext i hi; simp; cases x[i] <;> cases y[i] <;> simp
  rw [e1, e2, show (0#65).toInt = 0 from rfl] at h; omega

theorem bits_xor (x y : BitVec 65) : (x ^^^ y).toInt = x.toInt + y.toInt - 2 * (x &&& y).toInt := by
  have h := bits_split (x ||| y) (x &&& y)
  have e1 : (x ||| y) &&& ~~~(x &&& y) = x ^^^ y := by ext i hi; simp; cases x[i] <;> cases y[i] <;> rfl
  have e2 : (x ||| y) &&& (x &&& y) = x &&& y := by ext i hi; simp only [BitVec.getElem_and, BitVec.getElem_or]; cases x[i] <;> cases y[i] <;> rfl
  rw [e1, e2, bits_or] at h; omega

theorem bits_not (x : BitVec 65) : (~~~x).toInt = -1 - x.toInt := by
  have h1 := bits_split (BitVec.allOnes 65) x
  have e1 : BitVec.allOnes 65 &&& ~~~x = ~~~x := BitVec.allOnes_and
  have e2 : BitVec.allOnes 65 &&& x = x := BitVec.allOnes_and
  rw [e1, e2] at h1; rw [h1]; simp

theorem bitOr_eq {a b : Int} (ha : In65 a) (hb : In65 b) : bitOr a b = a + b - bitAnd a b := by
  unfold bitOr bitAnd; rw [bits_or, toInt_ofInt65 ha, toInt_ofInt65 hb]
theorem bitXor_eq {a b : Int} (ha : In65 a) (hb : In65 b) : bitXor a b = a + b - 2 * bitAnd a b := by
  unfold bitXor bitAnd; rw [bits_xor, toInt_ofInt65 ha, toInt_ofInt65 hb]
theorem bitAnd_not {a b : Int} (ha : In65 a) (hb : In65 b) : bitAnd a b = a - bitAnd a (-1 - b) := by
  unfold bitAnd
  have e : BitVec.ofInt 65 (-1 - b) = ~~~BitVec.ofInt 65 b := by
    apply BitVec.eq_of_toInt_eq; rw [bits_not, toInt_ofInt65 hb, toInt_ofInt65 (by unfold In65 at *; omega)]
  rw [e, bits_split, toInt_ofInt65 ha]; omega

/-! ## Constant masks -/

theorem and_split (x m k : Nat) : x &&& m = (x % 2 ^ k &&& m % 2 ^ k) + 2 ^ k * (x / 2 ^ k &&& m / 2 ^ k) := by
  rw [← Nat.and_div_two_pow, ← Nat.and_mod_two_pow]
  have := Nat.div_add_mod (x &&& m) (2 ^ k); omega

theorem and_zeros {x m k : Nat} (h : m % 2 ^ k = 0) : x &&& m = 2 ^ k * (x / 2 ^ k &&& m / 2 ^ k) := by
  rw [and_split x m k, h]; simp
theorem and_ones {x m k : Nat} (h : m % 2 ^ k = 2 ^ k - 1) : x &&& m = x % 2 ^ k + 2 ^ k * (x / 2 ^ k &&& m / 2 ^ k) := by
  rw [and_split x m k, h, Nat.and_two_pow_sub_one_eq_mod, Nat.mod_mod]

theorem and_bound (x m : Nat) : x &&& m ≤ m := Nat.and_le_right

/-- `bitAnd` with a mask that is not negative, on the digits of the number in two's complement. -/
theorem bitAnd_mask {a : Int} {m : Nat} (h : m < 2 ^ 64) : bitAnd a m = ((a % 2 ^ 65).toNat &&& m : Nat) := by
  unfold bitAnd
  have e1 : (BitVec.ofInt 65 a).toNat = (a % 2 ^ 65).toNat := by rw [BitVec.toNat_ofInt]; rfl
  have e2 : (BitVec.ofInt 65 (m : Int)).toNat = m := by rw [BitVec.toNat_ofInt]; omega
  have := and_bound (a % 2 ^ 65).toNat m
  rw [BitVec.toInt_eq_toNat_of_lt (by rw [BitVec.toNat_and, e1, e2]; omega), BitVec.toNat_and, e1, e2]

theorem mod_down {a : Int} {n k : Nat} (hk : k ≤ n) : (((a % 2 ^ n).toNat % 2 ^ k : Nat) : Int) = a % 2 ^ k := by
  have h1 : (0 : Int) < 2 ^ n := Int.pow_pos (by decide)
  have h2 : 0 ≤ a % 2 ^ n := Int.emod_nonneg _ (by omega)
  rw [Int.natCast_emod, Int.toNat_of_nonneg h2]
  have : ((2 ^ k : Nat) : Int) = 2 ^ k := by simp
  rw [this]
  exact Int.emod_emod_of_dvd _ ⟨2 ^ (n - k), by rw [← Int.pow_add]; congr 1; omega⟩

theorem div_down {a : Int} {n k : Nat} (hk : k ≤ n) : (a % 2 ^ n).toNat / 2 ^ k = ((a / 2 ^ k) % 2 ^ (n - k)).toNat := by
  have h1 : (0 : Int) < 2 ^ n := Int.pow_pos (by decide)
  have h2 : 0 ≤ a % 2 ^ n := Int.emod_nonneg _ (by omega)
  have hk' : (0 : Int) < 2 ^ k := Int.pow_pos (by decide)
  have e : (2 : Int) ^ n = 2 ^ k * 2 ^ (n - k) := by rw [← Int.pow_add]; congr 1; omega
  have h3 : a % 2 ^ n / 2 ^ k = (a / 2 ^ k) % 2 ^ (n - k) := by
    have d1 := Int.mul_ediv_add_emod a (2 ^ n)
    have d2 := Int.mul_ediv_add_emod (a / 2 ^ k) (2 ^ (n - k))
    have q : a / 2 ^ k / 2 ^ (n - k) = a / 2 ^ n := by rw [Int.ediv_ediv_of_nonneg (by omega), ← e]
    rw [q] at d2
    have : a = a % 2 ^ n + 2 ^ k * (2 ^ (n - k) * (a / 2 ^ n)) := by rw [← Int.mul_assoc, ← e]; omega
    have : a / 2 ^ k = a % 2 ^ n / 2 ^ k + 2 ^ (n - k) * (a / 2 ^ n) := by
      conv => lhs; rw [this]
      rw [Int.add_mul_ediv_left _ _ (by omega)]
    omega
  rw [← h3]
  have := Int.toNat_of_nonneg h2
  apply Int.ofNat.inj
  simp only [Int.ofNat_eq_natCast]
  rw [Int.natCast_ediv, this, Int.toNat_of_nonneg (Int.ediv_nonneg h2 (by omega))]; simp

/-- Numbers without a common digit: one is a multiple of a power of two, the other smaller than it. -/
theorem bitAnd_disjoint {a b : Int} {k : Nat} (hk : k ≤ 64) (ha : a % 2 ^ k = 0) (h0 : 0 ≤ b) (h1 : b < 2 ^ k) : bitAnd a b = 0 := by
  obtain ⟨m, rfl⟩ := Int.eq_ofNat_of_zero_le h0
  have hm : m < 2 ^ k := by have : ((2 ^ k : Nat) : Int) = 2 ^ k := by simp
                            omega
  have : 2 ^ k ≤ 2 ^ 64 := Nat.pow_le_pow_right (by decide) hk
  have low : (a % 2 ^ 65).toNat % 2 ^ k = 0 := by have := mod_down (a := a) (n := 65) (k := k) (by omega); omega
  rw [bitAnd_mask (by omega), and_split _ m k, low, Nat.div_eq_of_lt hm]; simp

end Selvage.Program
