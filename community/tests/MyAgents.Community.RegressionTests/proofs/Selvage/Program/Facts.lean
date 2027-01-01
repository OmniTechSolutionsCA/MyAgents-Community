import Selvage.Program.Terms
import Lean.Elab.Tactic.Omega

/-!
# Facts about products, quotients and common digits

`omega` treats a product of two unknowns, a quotient with an unknown divisor and `bitAnd` of two unknowns as names without a meaning.
`sel_facts` looks for them in the goal and in what is known on the path, and adds what the ranges of their operands say about them. Every
fact is a theorem below, its conditions are proven by `omega`; which facts are tried proves nothing.
-/

namespace Selvage.Program
open Lean Meta Elab Tactic

section
variable {a b c l l' u u' : Int}

theorem product_ll (h : l ≤ a) (h' : l' ≤ b) : l * b + l' * a - l * l' ≤ a * b := by
  have := Int.mul_nonneg (Int.sub_nonneg_of_le h) (Int.sub_nonneg_of_le h')
  rw [Int.sub_mul, Int.mul_sub, Int.mul_sub, Int.mul_comm a l'] at this; omega
theorem product_uu (h : a ≤ u) (h' : b ≤ u') : u * b + u' * a - u * u' ≤ a * b := by
  have := Int.mul_nonneg (Int.sub_nonneg_of_le h) (Int.sub_nonneg_of_le h')
  rw [Int.sub_mul, Int.mul_sub, Int.mul_sub, Int.mul_comm a u'] at this; omega
theorem product_lu (h : l ≤ a) (h' : b ≤ u') : a * b ≤ l * b + u' * a - l * u' := by
  have := Int.mul_nonneg (Int.sub_nonneg_of_le h) (Int.sub_nonneg_of_le h')
  rw [Int.sub_mul, Int.mul_sub, Int.mul_sub, Int.mul_comm a u'] at this; omega
theorem product_ul (h : a ≤ u) (h' : l' ≤ b) : a * b ≤ u * b + l' * a - u * l' := by
  have := Int.mul_nonneg (Int.sub_nonneg_of_le h) (Int.sub_nonneg_of_le h')
  rw [Int.sub_mul, Int.mul_sub, Int.mul_sub, Int.mul_comm a l'] at this; omega

/-- Two products with a common factor are ordered as their other factors are. -/
theorem ordered_l (h : a ≤ c) (h' : l ≤ b) : l * c - l * a ≤ c * b - a * b := by
  have := Int.mul_nonneg (Int.sub_nonneg_of_le h) (Int.sub_nonneg_of_le h')
  rw [Int.sub_mul, Int.mul_sub, Int.mul_sub, Int.mul_comm c l, Int.mul_comm a l] at this; omega
theorem ordered_u (h : a ≤ c) (h' : b ≤ u) : c * b - a * b ≤ u * c - u * a := by
  have := Int.mul_nonneg (Int.sub_nonneg_of_le h) (Int.sub_nonneg_of_le h')
  rw [Int.sub_mul, Int.mul_sub, Int.mul_sub, Int.mul_comm c u, Int.mul_comm a u] at this; omega

theorem quotient (h : 0 ≤ a) (h' : 1 ≤ b) : 0 ≤ a.tdiv b ∧ a.tdiv b ≤ a ∧ b * a.tdiv b ≤ a ∧ a < b * a.tdiv b + b := by
  rw [Int.tdiv_eq_ediv_of_nonneg h]
  have h1 := Int.mul_ediv_add_emod a b
  have h2 := Int.emod_nonneg a (show b ≠ 0 by omega)
  have h3 := Int.emod_lt_of_pos a (show 0 < b by omega)
  exact ⟨Int.ediv_nonneg h (by omega), Int.ediv_le_self _ h, by omega, by omega⟩

/-- Whatever the signs: a divisor of 1 or -1 keeps the size of the number, any other at least halves it. -/
theorem quotient_signed (h : b ≠ 0) : b = 1 ∧ a.tdiv b = a ∨ b = -1 ∧ a.tdiv b = -a ∨
    (b < -1 ∨ 1 < b) ∧ (0 ≤ a ∧ -a ≤ 2 * a.tdiv b ∧ 2 * a.tdiv b ≤ a ∨ a ≤ 0 ∧ a ≤ 2 * a.tdiv b ∧ 2 * a.tdiv b ≤ -a) := by
  have pos (x y : Int) (hx : 0 ≤ x) (hy : 2 ≤ y) : 0 ≤ x.tdiv y ∧ 2 * x.tdiv y ≤ x := by
    obtain ⟨h1, _, h3, _⟩ := quotient hx (show 1 ≤ y by omega)
    have := Int.mul_le_mul_of_nonneg_right hy h1
    omega
  by_cases h1 : b = 1
  · subst h1; simp
  by_cases h2 : b = -1
  · subst h2; right; left; exact ⟨rfl, by rw [Int.tdiv_neg, Int.tdiv_one]⟩
  right; right
  refine ⟨by omega, ?_⟩
  rcases Int.le_total 0 a with ha | ha <;> rcases Int.le_total 0 b with hb | hb
  · have := pos a b ha (by omega); left; omega
  · have := pos a (-b) ha (by omega); rw [Int.tdiv_neg] at this; left; omega
  · have := pos (-a) b (by omega) (by omega); rw [Int.neg_tdiv] at this; right; omega
  · have := pos (-a) (-b) (by omega) (by omega); rw [Int.neg_tdiv, Int.tdiv_neg] at this; right; omega

/-- What two numbers have in common in binary is in each of them. -/
theorem common (h : 0 ≤ a) (h' : 0 ≤ b) (ha : a < 18446744073709551616) (hb : b < 18446744073709551616) :
    0 ≤ bitAnd a b ∧ bitAnd a b ≤ a ∧ bitAnd a b ≤ b := by
  obtain ⟨m, rfl⟩ := Int.eq_ofNat_of_zero_le h
  obtain ⟨n, rfl⟩ := Int.eq_ofNat_of_zero_le h'
  rw [bitAnd_mask (by omega)]
  have : ((m : Int) % 2 ^ 65).toNat = m := by omega
  have h1 : m &&& n ≤ m := Nat.and_le_left
  have h2 : m &&& n ≤ n := Nat.and_le_right
  rw [this]; omega

theorem apart (k : Nat) (hk : k ≤ 64) (p : Int) (hp : p = 2 ^ k) (h : a % p = 0) (h0 : 0 ≤ b) (h1 : b < p) : bitAnd a b = 0 := by
  subst hp; exact bitAnd_disjoint hk h h0 h1
theorem apart' (k : Nat) (hk : k ≤ 64) (p : Int) (hp : p = 2 ^ k) (h : a % p = 0) (h0 : 0 ≤ b) (h1 : b < p) : bitAnd b a = 0 := by
  rw [bitAnd_comm]; exact apart k hk p hp h h0 h1

/-- The low digits of what two numbers have in common are what their low digits have in common. -/
theorem common_low (k : Nat) (hk : k ≤ 64) (p : Int) (hp : p = 2 ^ k) (a b : Int) : bitAnd a b % p = bitAnd (a % p) (b % p) := by
  subst hp
  have h1 : (0 : Int) < 2 ^ k := Int.pow_pos (by decide)
  have h2 : 2 ^ k ≤ 2 ^ 64 := Nat.pow_le_pow_right (by decide) hk
  have cast : ((2 ^ k : Nat) : Int) = 2 ^ k := by simp
  obtain ⟨n, hn⟩ := Int.eq_ofNat_of_zero_le (Int.emod_nonneg b (show (2 : Int) ^ k ≠ 0 by omega))
  obtain ⟨m, hm⟩ := Int.eq_ofNat_of_zero_le (Int.emod_nonneg a (show (2 : Int) ^ k ≠ 0 by omega))
  have h3 := Int.emod_lt_of_pos b h1
  have h4 := Int.emod_lt_of_pos a h1
  have low (c : Int) (r : Nat) (h : c % 2 ^ k = r) : (BitVec.ofInt 65 c).toNat % 2 ^ k = r := by
    have := mod_down (a := c) (n := 65) (k := k) (by omega)
    rw [BitVec.toNat_ofInt]; have e : ((2 ^ 65 : Nat) : Int) = 2 ^ 65 := by simp
    rw [e]; omega
  have hr : bitAnd (a % 2 ^ k) (b % 2 ^ k) = ((m &&& n : Nat) : Int) := by
    rw [hn, bitAnd_mask (by omega), hm]
    have : ((m : Int) % 2 ^ 65).toNat = m := by omega
    rw [this]
  have hl : bitAnd a b % 2 ^ k = (((BitVec.ofInt 65 a &&& BitVec.ofInt 65 b).toNat % 2 ^ k : Nat) : Int) := by
    unfold bitAnd
    generalize BitVec.ofInt 65 a &&& BitVec.ofInt 65 b = x
    have d : (2 : Int) ^ k ∣ 2 ^ 65 := ⟨2 ^ (65 - k), by rw [← Int.pow_add]; congr 1; omega⟩
    rw [BitVec.toInt_eq_msb_cond, Int.natCast_emod, cast]
    split
    · have e : ((2 ^ 65 : Nat) : Int) = 2 ^ 65 := by simp
      rw [e, Int.sub_emod, Int.emod_eq_zero_of_dvd d]; simp
    · rfl
  rw [hl, hr, BitVec.toNat_and, Nat.and_mod_two_pow, low a m hm, low b n hn]
end

private def int? (e : Lean.Expr) : Option Int := e.int?

/-- The terms `omega` has no meaning for, inner ones first. -/
private partial def opaqueTerms (e : Lean.Expr) (found : Array Lean.Expr) : Array Lean.Expr :=
  if e.hasLooseBVars then found else
  let found := e.getAppArgs.foldl (fun f a => opaqueTerms a f) found
  let new := match e.getAppFnArgs with
    | (``HMul.hMul, #[.const ``Int _, _, _, _, a, b]) => (int? a).isNone && (int? b).isNone
    | (``Int.tdiv, #[_, b]) => (int? b).isNone
    | (``Selvage.bitAnd, #[_, _]) => true
    | _ => false
  if new && !found.contains e then found.push e else found

/-- The numbers a term is compared with. -/
private partial def limits (e : Lean.Expr) (t : Lean.Expr) (found : Array Int) : Array Int :=
  let found := e.getAppArgs.foldl (fun f a => limits a t f) found
  let add (a b : Lean.Expr) := if a == t then match int? b with
    | some n => #[n - 1, n, n + 1].foldl (fun f n => if f.contains n then f else f.push n) found
    | none => found else found
  match e.getAppFnArgs with
  | (``LE.le, #[_, _, a, b]) | (``LT.lt, #[_, _, a, b]) | (``GE.ge, #[_, _, a, b]) | (``GT.gt, #[_, _, a, b]) | (``Eq, #[_, a, b]) =>
    if a == t then add a b else add b a
  | _ => found

def byOmega (type : Lean.Expr) : TacticM (Option Lean.Expr) := do
  let state ← saveState
  let goal ← mkFreshExprMVar type
  try
    let rest ← Tactic.run goal.mvarId! (evalTactic (← `(tactic| omega)))
    if rest.isEmpty then return some (← instantiateMVars goal) else state.restore; return none
  catch _ => state.restore; return none

private def fact (proof : Lean.Expr) : TacticM Unit := withMainContext do
  let type ← instantiateMVars (← inferType proof)
  if (← getLCtx).any fun d => d.type == type then return
  let goal ← (← getMainGoal).assert `fact type proof
  let (_, goal) ← goal.intro1
  replaceMainGoal [goal]

/-- What is known on the path, and the goal. -/
private def known : TacticM (Array Lean.Expr) := withMainContext do
  let mut all := #[← instantiateMVars (← (← getMainGoal).getType)]
  for d in ← getLCtx do
    unless d.isImplementationDetail do
      if ← isProp d.type then all := all.push (← instantiateMVars d.type)
  return all

/-- Candidates for a lower and an upper bound of a term. -/
private partial def range (all : Array Lean.Expr) (e : Lean.Expr) : TacticM (Option Int × Option Int) := do
  if let some n := int? e then return (some n, some n)
  let both (f : Int → Int → Int) (a b : Option Int) : Option Int := do return f (← a) (← b)
  match e.getAppFnArgs with
  | (``HAdd.hAdd, #[_, _, _, _, a, b]) => let (l, u) ← range all a; let (l', u') ← range all b; return (both (· + ·) l l', both (· + ·) u u')
  | (``HSub.hSub, #[_, _, _, _, a, b]) => let (l, u) ← range all a; let (l', u') ← range all b; return (both (· - ·) l u', both (· - ·) u l')
  | (``HDiv.hDiv, #[_, _, _, _, a, b]) =>
    let (l, u) ← range all a
    return match int? b with | some k => if 0 < k then (l.map (· / k), u.map (· / k)) else (none, none) | none => (none, none)
  | (``HMul.hMul, #[_, _, _, _, a, b]) =>
    let (l, u) ← range all a; let (l', u') ← range all b
    match l, u, l', u' with
    | some l, some u, some l', some u' => let p := [l * l', l * u', u * l', u * u']; return (p.min?, p.max?)
    | some l, _, some l', _ => return (if 0 ≤ l && 0 ≤ l' then some (l * l') else none, none)
    | _, _, _, _ => return (none, none)
  | _ =>
    -- A remainder has bounds of its own; what the path says can be stronger.
    let own := match e.getAppFnArgs with | (``HMod.hMod, #[_, _, _, _, _, b]) => (match int? b with | some k => #[0, k - 1] | none => #[0]) | _ => #[0]
    let numbers := all.foldl (fun f h => limits h e f) own
    let sorted := numbers.qsort (· < ·)
    -- What holds for one number holds for every weaker one, so half of the candidates go with each question.
    let first (ns : Array Int) (p : Int → MetaM Lean.Expr) : TacticM (Option Int) := do
      let mut low := 0
      let mut high := ns.size
      while low < high do
        let middle := (low + high) / 2
        if (← byOmega (← p ns[middle]!)).isSome then high := middle else low := middle + 1
      return ns[low]?
    return (← first sorted.reverse fun n => mkAppM ``LE.le #[toExpr n, e], ← first sorted fun n => mkAppM ``LE.le #[e, toExpr n])

/-- The bounds of a term, each with its proof. -/
private def bounds (seen : IO.Ref (Std.HashMap Lean.Expr (Option Lean.Expr × Option Lean.Expr))) (all : Array Lean.Expr) (e : Lean.Expr) :
    TacticM (Option Lean.Expr × Option Lean.Expr) := do
  if let some known := (← seen.get)[e]? then return known
  let (l, u) ← range all e
  let prove (n : Option Int) (p : Int → MetaM Lean.Expr) : TacticM (Option Lean.Expr) := match n with
    | some n => do byOmega (← p n)
    | none => return none
  let result := (← prove l fun n => mkAppM ``LE.le #[toExpr n, e], ← prove u fun n => mkAppM ``LE.le #[e, toExpr n])
  seen.modify (·.insert e result)
  return result

/-- More terms than this are not looked at. -/
private def most := 24

/-- Adds the facts. The goal is refuted, so that it counts as known where it bounds an operand. -/
elab "sel_facts" : tactic => withMainContext do
  let seen ← IO.mkRef {}
  let mut done : Array Lean.Expr := #[]
  for _ in [0:most] do
    let all ← known
    let some e := (all.foldl (fun f h => opaqueTerms h f) #[]).find? (!done.contains ·) | break
    done := done.push e
    withMainContext do
      match e.getAppFnArgs with
      | (``HMul.hMul, #[_, _, _, _, a, b]) =>
        -- A sum as a factor: the product is a sum of products.
        let split := match a.getAppFnArgs, b.getAppFnArgs with
          | (``HAdd.hAdd, _), _ => some (``Int.add_mul) | (``HSub.hSub, _), _ => some (``Int.sub_mul)
          | _, (``HAdd.hAdd, _) => some (``Int.mul_add) | _, (``HSub.hSub, _) => some (``Int.mul_sub)
          | (``HMul.hMul, _), _ => some (``Int.mul_assoc) | _, (``HMul.hMul, _) => some (``Int.mul_left_comm) | _, _ => none
        if let some law := split then
          let args := if (``Int.add_mul == law || ``Int.sub_mul == law || ``Int.mul_assoc == law) then #[a.appFn!.appArg!, a.appArg!, b] else #[a, b.appFn!.appArg!, b.appArg!]
          fact (← mkAppM law args)
        for (c, other) in done.filterMap fun d => match d.getAppFnArgs with | (``HMul.hMul, #[_, _, _, _, c, d']) => some (c, d') | _ => none do
          withMainContext do
          if c == b && other == a && a != b then fact (← mkAppM ``Int.mul_comm #[a, b])
          else if other == b && c != a then
            for (x, y) in [(a, c), (c, a)] do
              if let some h ← byOmega (← mkAppM ``LE.le #[x, y]) then
                let (l, u) ← bounds seen all b
                if let some l := l then fact (← mkAppM ``ordered_l #[h, l])
                if let some u := u then withMainContext do fact (← mkAppM ``ordered_u #[h, u])
        let (l, u) ← withMainContext do bounds seen all a
        let (l', u') ← withMainContext do bounds seen all b
        for (law, h, h') in [(``product_ll, l, l'), (``product_uu, u, u'), (``product_lu, l, u'), (``product_ul, u, l')] do
          if let (some h, some h') := (h, h') then withMainContext do fact (← mkAppM law #[h, h'])
      | (``Int.tdiv, #[a, b]) =>
        if let (some h, some h') := (← byOmega (← mkAppM ``LE.le #[toExpr (0 : Int), a]), ← byOmega (← mkAppM ``LE.le #[toExpr (1 : Int), b])) then
          fact (← mkAppM ``quotient #[h, h'])
        else if let some h ← byOmega (← mkAppM ``Ne #[b, toExpr (0 : Int)]) then fact (← mkAppOptM ``quotient_signed #[some a, some b, some h])
      | (``Selvage.bitAnd, #[a, b]) =>
        let zero := toExpr (0 : Int)
        let (some h, some h') := (← byOmega (← mkAppM ``LE.le #[zero, a]), ← byOmega (← mkAppM ``LE.le #[zero, b])) |
          for k in [32, 64] do
            let p := toExpr (2 ^ k : Int)
            fact (← mkAppM ``common_low #[toExpr k, ← mkDecideProof (← mkAppM ``LE.le #[toExpr k, toExpr 64]), p,
              ← mkDecideProof (← mkEq p (← mkAppM ``HPow.hPow #[toExpr (2 : Int), toExpr k])), a, b])
          return
        let top := toExpr (18446744073709551616 : Int)
        if let (some t, some t') := (← byOmega (← mkAppM ``LT.lt #[a, top]), ← byOmega (← mkAppM ``LT.lt #[b, top])) then
          fact (← mkAppM ``common #[h, h', t, t'])
        for (law, x, y, hy) in [(``apart, a, b, h'), (``apart', b, a, h)] do
          -- The smallest power of two above the one; the other must be a multiple of it.
          let some (_, n) := some (← withMainContext do range all y) | continue
          let some n := n | continue
          let some k := (List.range 65).find? fun k => n < 2 ^ k | continue
          let p := toExpr (2 ^ k : Int)
          withMainContext do
            let some hm ← byOmega (← mkEq (← mkAppM ``HMod.hMod #[x, p]) zero) | return
            let some hlt ← byOmega (← mkAppM ``LT.lt #[y, p]) | return
            fact (← mkAppM law #[toExpr k, ← mkDecideProof (← mkAppM ``LE.le #[toExpr k, toExpr 64]), p,
              ← mkDecideProof (← mkEq p (← mkAppM ``HPow.hPow #[toExpr (2 : Int), toExpr k])), hm, hy, hlt])
      | _ => pure ()

/-- Fails if nothing on the path divides by an unknown number or takes the bits of one. -/
elab "sel_quotients" : tactic => do
  unless ((← known).foldl (fun f h => opaqueTerms h f) #[]).any fun e => e.getAppFn.isConstOf ``Int.tdiv || e.getAppFn.isConstOf ``Selvage.bitAnd do
    throwError "no quotient"

/-- The condition of a choice inside a term, inner ones first. -/
private partial def choice? (e : Lean.Expr) : Option Lean.Expr :=
  e.getAppArgs.findSome? choice? <|> match e.getAppFnArgs with
    | (``ite, #[_, c, _, _, _]) => if c.hasLooseBVars then none else some c
    | _ => none

/-- The condition of a choice that `omega` does not see, because it stands in a term without a meaning for it. -/
def openChoice : TacticM (Option Lean.Expr) := do
  return ((← known).foldl (fun f h => opaqueTerms h f) #[]).findSome? choice?

/-- The variables of which a remainder is taken. -/
private partial def reduced (e : Lean.Expr) (found : Array (Lean.Expr × Lean.Expr)) : Array (Lean.Expr × Lean.Expr) :=
  let found := e.getAppArgs.foldl (fun f a => reduced a f) found
  match e.getAppFnArgs with
  | (``HMod.hMod, #[_, _, _, _, a, k]) => if a.isFVar && (int? k).isSome && !found.contains (a, k) then found.push (a, k) else found
  | _ => found

/-- `sel_ranges` replaces `y % k ≤ 1000` by `y ≤ 1000`; that `y` is not negative was known from the remainder alone.
    The bounds that allow the step are therefore kept as facts. -/
elab "sel_kept" : tactic => withMainContext do
  for (a, k) in (← known).foldl (fun f h => reduced h f) #[] do
    withMainContext do
      if let some low ← byOmega (← mkAppM ``LE.le #[toExpr (0 : Int), a]) then
        if let some high ← byOmega (← mkAppM ``LT.lt #[a, k]) then
          fact low
          withMainContext do fact high

end Selvage.Program
